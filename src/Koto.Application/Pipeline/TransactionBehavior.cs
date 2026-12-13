using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Koto.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koto.Application;

/// <summary>
/// Pipeline behavior that wraps every command in a unit of work (<see cref="IUnitOfWork"/>); queries
/// (<see cref="IQuery{TResult}"/>) are passed through unchanged. Only the behavior commits: a commit from the handler
/// throws (<see cref="CommandTransaction.EnsureTheCommandCommits"/>).
/// Opens the unit of work (a database transaction held while the handler runs), commits on a successful result and
/// rolls back on a failure result or a thrown exception: whatever the handler did, raw SQL included, is undone. The
/// commit runs the domain event handlers in the same transaction (ADR-040); a handler that refuses
/// (<see cref="DomainEventRefusedException"/>) refuses the command, which is answered with the handler's errors. The
/// commit then refreshes the read models the command asked for (ADR-045); a projection that refuses
/// (<see cref="ReadModelRefusedException"/>) refuses the command the same way.
/// A command never runs inside another command (<see cref="NestedCommandException"/>), so every command owns its
/// transaction.
/// <para>
/// A write conflict is a value, not a crash (ADR-029, ADR-035). When the command loses a race to another request,
/// the owner of the transaction rolls back everything the attempt did (tracked changes, raw SQL, the events waiting
/// for the commit) and runs the handler again <b>in the same DI scope</b>, so the state the request put into the
/// scope (the current user, the tenant) is still there, up to <see cref="TransactionBehaviorOptions.MaxAttempts"/>
/// times. Behaviors registered before this one (logging, validation) run once per request.
/// Recognised anywhere in the exception chain:
/// <list type="bullet">
///   <item><c>System.Data.DBConcurrencyException</c> (optimistic concurrency: EF Core and Marten units of work throw it),
///   or a <c>DbException</c> with SQLSTATE <c>40001</c> (serialization failure), <c>40P01</c> (deadlock) or
///   <c>55P03</c> (lock timeout: a lock taken by <c>LockAsync</c> waits at most two seconds):
///   when the attempts run out, the result is <see cref="AggregateConflict"/> (<c>general.aggregate.conflict</c>, 409);</item>
///   <item>a <c>DbException</c> with SQLSTATE <c>23505</c> (unique violation): repeated as well, because on the
///   next attempt the handler usually sees the row that won and answers in domain terms; when the attempts run out,
///   <see cref="AggregateAlreadyExists"/> (<c>general.aggregate.already-exists</c>, 409).</item>
/// </list>
/// Any other exception is rethrown unchanged after the rollback.
/// </para>
/// <para>
/// Every attempt records how long it held the transaction (<c>koto.transaction.duration</c>); one that held it longer
/// than <see cref="TransactionBehaviorOptions.SlowTransactionThreshold"/> is logged at <c>Warning</c>: its connection
/// was taken from the pool all that time, usually by a call to another system inside the command. An attempt that
/// ended in a lost race for a row (a deadlock, a serialization failure, a lock timeout, a row changed by another
/// command) waited for that row instead, and its warning says so (event 1103, not 1102).
/// </para>
/// <para>
/// Between attempts the behavior waits a random 5–25 ms times the number of the attempt that lost (jitter), so
/// competing requests do not meet again at once.
/// </para>
/// <para>
/// A repeat is visible but not loud: the request stays one request in <c>koto.requests</c>; each lost race adds an
/// event <c>koto.conflict</c> to the request's span, counts in <c>koto.conflicts</c> (<c>retried</c> or
/// <c>gave-up</c>) and is logged at <c>Debug</c> without a stack trace; the span gets <c>koto.attempts</c>. A command
/// that gave up is logged once at <c>Warning</c> (event 1104), with what helps: <c>LockAsync</c> of the repository for
/// aggregates other commands change at the same time. For a unique violation it names the key, in the database's
/// words (the first line of its message: the constraint, not the values of the row).
/// </para>
/// </summary>
/// <typeparam name="TRequest">The command or query type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public sealed class TransactionBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
{
    private static readonly bool IsCommand = typeof(ICommandBase).IsAssignableFrom(typeof(TRequest));

    private readonly IUnitOfWork _uow;
    private readonly int _maxAttempts;
    private readonly TimeSpan _slowTransaction;
    private readonly ILogger _logger;
    private readonly bool _outgoingCallsWatched;

    /// <summary>Initializes the behavior.</summary>
    /// <param name="uow">The unit of work of the current scope.</param>
    /// <param name="options">Number of attempts and the slow transaction threshold; <c>AddTransactionBehavior(…)</c> registers them.</param>
    /// <param name="logger">Logs a lost race at <c>Debug</c> and a slow transaction at <c>Warning</c>; optional.</param>
    /// <param name="outgoingCallsWatched">
    /// Present when the service counts its calls to other systems (<see cref="CommandTransaction.WatchOutgoingCalls"/>);
    /// without it the slow transaction warning does not claim the attempt made none.
    /// </param>
    public TransactionBehavior(
        IUnitOfWork uow,
        TransactionBehaviorOptions? options = null,
        ILogger<TransactionBehavior<TRequest, TResponse>>? logger = null,
        OutgoingCallsWatched? outgoingCallsWatched = null)
    {
        _uow = uow;
        _outgoingCallsWatched = outgoingCallsWatched is not null;
        options ??= TransactionBehaviorOptions.Default;
        _maxAttempts = options.MaxAttempts;
        _slowTransaction = options.SlowTransactionThreshold;
        _logger = logger ?? (ILogger)NullLogger.Instance;
    }

    /// <inheritdoc/>
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(next);

        if (!IsCommand)
            return await next().ConfigureAwait(false);

        // The span of this request (koto.command), captured before the handler starts spans of its own.
        var span = Activity.Current;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await RunOnceAsync(next, ct).ConfigureAwait(false);
                RetryTelemetry.Attempts(span, attempt);
                return response;
            }
            catch (DomainEventRefusedException refused) when (FromErrors is not null)
            {
                // A domain event handler refused: the command is refused with its errors, nothing was committed.
                RetryTelemetry.Attempts(span, attempt);
                return FromErrors(refused.Errors);
            }
            catch (ReadModelRefusedException refused) when (FromErrors is not null)
            {
                // A projection of a read model refused: the same answer, and nothing was committed either.
                RetryTelemetry.Attempts(span, attempt);
                return FromErrors(refused.Errors);
            }
            catch (Exception ex) when (Classify(ex) is { } conflict)
            {
                var givingUp = attempt >= _maxAttempts;
                RetryTelemetry.Conflict(span, typeof(TRequest), attempt, givingUp, ex);
                if (givingUp)
                {
                    RetryTelemetry.Attempts(span, attempt);
                    ReportGaveUp(conflict, attempt, ex);
                    return Failure(conflict, attempt, ex);
                }

                TransactionBehaviorLog.Repeating(_logger, Name, attempt, _maxAttempts, ex.GetType().Name);
                await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private static readonly string Name = typeof(TRequest).Name;

    private async Task<TResponse> RunOnceAsync(Func<Task<TResponse>> next, CancellationToken ct)
    {
        await _uow.BeginTransactionAsync(ct).ConfigureAwait(false);
        var flow = RunningCommand.BeginAttempt(typeof(TRequest));
        var startedAt = Stopwatch.GetTimestamp();
        var outcome = TransactionTelemetry.RolledBack;
        Exception? failure = null;
        try
        {
            var response = await next().ConfigureAwait(false);
            if (response is IResultBase { IsFailure: true })
            {
                // A domain failure discards the tracked mutations instead of committing them.
                await _uow.RollbackAsync(ct).ConfigureAwait(false);
                return response;
            }

            RunningCommand.AllowTheCommit(flow);
            await _uow.CommitAsync(ct).ConfigureAwait(false);
            RunningCommand.Committed(flow);
            outcome = TransactionTelemetry.Committed;
            return response;
        }
        catch (Exception cause)
        {
            failure = cause;
            await RollbackKeepingTheCauseAsync(cause).ConfigureAwait(false);
            throw;
        }
        finally
        {
            var held = Stopwatch.GetElapsedTime(startedAt);
            TransactionTelemetry.Held(typeof(TRequest), held, outcome);
            if (_slowTransaction >= TimeSpan.Zero && held > _slowTransaction)
                ReportSlow(held, failure, flow.OutgoingCalls);
            RunningCommand.EndAttempt(flow);
        }
    }

    // An attempt that lost a race for a row spent its time waiting for that row (a deadlock costs the database's
    // deadlock_timeout, 1 s on PostgreSQL): the warning says so instead of suspecting a call to another system.
    // Otherwise it says what the sensor of outgoing calls saw in this attempt (CommandTransaction).
    private void ReportSlow(TimeSpan held, Exception? failure, int outgoingCalls)
    {
        var elapsed = (long)held.TotalMilliseconds;
        var threshold = (long)_slowTransaction.TotalMilliseconds;
        if (failure is not null && LostRowRace(failure) is { } race)
            TransactionBehaviorLog.WaitedForARow(_logger, Name, elapsed, threshold, race);
        else if (outgoingCalls > 0)
            TransactionBehaviorLog.Slow(_logger, Name, elapsed, threshold, outgoingCalls);
        else if (_outgoingCallsWatched)
            TransactionBehaviorLog.SlowWithoutCalls(_logger, Name, elapsed, threshold, null);
        else
            TransactionBehaviorLog.SlowCallsNotCounted(_logger, Name, elapsed, threshold, null);
    }

    // The command answers 409: say what it lost and what helps. Two aggregates that other commands change at the same
    // time stop conflicting when the command locks them before it reads them; a lock that timed out means the rows were
    // locked, and the one who held them was slow.
    private void ReportGaveUp(Conflict conflict, int attempts, Exception exception)
    {
        var race = LostRowRace(exception) ?? "changed by another command";
        // Which key: with a second unique index (an email, a number) the 409 alone does not say.
        if (conflict == Conflict.Duplicate && WhatTheDatabaseSaid(exception) is { } said)
            race = $"{race}: {said}";
        var advice = conflict switch
        {
            Conflict.Duplicate => "it answers general.aggregate.already-exists",
            _ when race == LockTimeout =>
                "it answers general.aggregate.conflict. It waited for rows other commands had locked, and they held them " +
                "too long: look for a slow command over the same aggregates",
            _ => "it answers general.aggregate.conflict. If it changes aggregates that other commands change at the same " +
                 "time, lock them before reading them: await repository.LockAsync([first, second], ct) at the start of the " +
                 "handler takes their rows in the order of their ids, so the commands wait in turn instead of conflicting",
        };
        TransactionBehaviorLog.GaveUp(_logger, Name, attempts, race, advice);
    }

    private const string LockTimeout = "lock timeout";

    // What the database said when the attempt lost a race for a row; null for any other failure.
    private static string? LostRowRace(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (IsA(current, "System.Data.DBConcurrencyException"))
                return "changed by another command";
            if (IsA(current, "System.Data.Common.DbException"))
            {
                switch (current.GetType().GetProperty("SqlState")?.GetValue(current) as string)
                {
                    case "40P01":
                        return "deadlock";
                    case "40001":
                        return "serialization failure";
                    case "55P03":
                        return LockTimeout;
                    case "23505":
                        return "the same key written by another command";
                }
            }
        }

        return null;
    }

    // The first line of the message of a unique violation: for PostgreSQL the name of the constraint
    // (23505: duplicate key value violates unique constraint "IX_Users_Email"). The values of the row are in the
    // DETAIL, on a later line, and stay out of the log.
    private static string? WhatTheDatabaseSaid(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (IsA(current, "System.Data.Common.DbException")
                && current.GetType().GetProperty("SqlState")?.GetValue(current) as string == "23505")
            {
                var message = current.Message.AsSpan().Trim();
                var end = message.IndexOfAny('\r', '\n');
                var line = (end < 0 ? message : message[..end]).TrimEnd();
                return line.IsEmpty ? null : line.ToString();
            }
        }

        return null;
    }

    // The exception that broke the command is what the caller needs to see; a rollback that fails as well
    // must not replace it.
    private async Task RollbackKeepingTheCauseAsync(Exception cause)
    {
        try
        {
            await _uow.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception rollbackFailure)
        {
            throw new AggregateException(
                "The command failed and so did the rollback; the first inner exception is the cause.",
                cause, rollbackFailure);
        }
    }

    private static TimeSpan Backoff(int attempt) =>
        // Spreads the competing requests apart; grows with every lost race.
        TimeSpan.FromMilliseconds(Random.Shared.Next(5, 25) * attempt);

    private enum Conflict
    {
        Concurrency,
        Duplicate,
    }

    private static Conflict? Classify(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (IsA(current, "System.Data.DBConcurrencyException"))
                return Conflict.Concurrency;
            if (IsA(current, "System.Data.Common.DbException"))
            {
                switch (current.GetType().GetProperty("SqlState")?.GetValue(current) as string)
                {
                    case "40001" or "40P01" or "55P03":
                        return Conflict.Concurrency;
                    case "23505":
                        return Conflict.Duplicate;
                }
            }
        }

        return null;
    }

    // By name: the application layer does not reference System.Data.Common (Layers.Infrastructure), and these two
    // BCL types are all it needs to know about storage.
    private static bool IsA(Exception exception, string typeName)
    {
        for (var type = exception.GetType(); type is not null; type = type.BaseType)
        {
            if (string.Equals(type.FullName, typeName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static TResponse Failure(Conflict conflict, int attempts, Exception exception)
    {
        if (FromErrors is null)
        {
            // Not an AppResult: there is no value to answer with.
            ExceptionDispatchInfo.Capture(exception).Throw();
        }

        Error error = conflict == Conflict.Concurrency
            ? new AggregateConflict(attempts)
            : new AggregateAlreadyExists(attempts);
        return FromErrors([EnrichedError.From(error)]);
    }

    // ── Typed access to the result factory, built once per closed type ──

    private static readonly Func<IReadOnlyList<EnrichedError>, TResponse>? FromErrors = BuildFromErrors();

    private static Func<IReadOnlyList<EnrichedError>, TResponse>? BuildFromErrors()
    {
        if (!typeof(IResultBase).IsAssignableFrom(typeof(TResponse))
            || !typeof(IAppResultFactory<>).MakeGenericType(typeof(TResponse)).IsAssignableFrom(typeof(TResponse)))
            return null;

        return typeof(TransactionBehaviorReflection)
            .GetMethod(nameof(TransactionBehaviorReflection.FromErrors), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(TResponse))
            .CreateDelegate<Func<IReadOnlyList<EnrichedError>, TResponse>>();
    }
}

/// <summary>Generic helpers that <see cref="TransactionBehavior{TRequest,TResponse}"/> closes once per type.</summary>
internal static class TransactionBehaviorReflection
{
    internal static TResult FromErrors<TResult>(IReadOnlyList<EnrichedError> errors)
        where TResult : IResultBase, IAppResultFactory<TResult> =>
        TResult.FromErrors(errors);
}

internal static partial class TransactionBehaviorLog
{
    // A lost race is expected under load and is followed by a repeat: no stack trace, not an error. When the
    // attempts run out, the failed result (general.aggregate.conflict) is what LoggingBehavior reports.
    [LoggerMessage(EventId = 1101, Level = LogLevel.Debug,
        Message = "{Request} lost a write conflict on attempt {Attempt} of {MaxAttempts} ({Conflict}); repeating it")]
    public static partial void Repeating(ILogger logger, string request, int attempt, int maxAttempts, string conflict);

    // The owner's decisions B7 (round 4) and 10 (round 5): the sensor of outgoing calls (CommandTransaction) tells which
    // it was. It sees only HttpClient from IHttpClientFactory, and the text says no more than that.
    [LoggerMessage(EventId = 1102, Level = LogLevel.Warning,
        Message = "{Request} held its transaction for {ElapsedMs} ms, longer than {ThresholdMs} ms; HTTP calls through " +
                  "IHttpClientFactory inside it: {OutgoingCalls}. Its database connection was busy all that time: a call to " +
                  "another system belongs before or after the command")]
    public static partial void Slow(ILogger logger, string request, long elapsedMs, long thresholdMs, int outgoingCalls);

    // The same event as Slow: one id for "a transaction was slow", whatever the cause. LoggerMessage.Define, because the
    // generator allows an id once per class.
    public static readonly Action<ILogger, string, long, long, Exception?> SlowWithoutCalls =
        LoggerMessage.Define<string, long, long>(LogLevel.Warning, new EventId(1102, nameof(Slow)),
            "{Request} held its transaction for {ElapsedMs} ms, longer than {ThresholdMs} ms, and made no HTTP calls through " +
            "IHttpClientFactory: the command waited for rows or ran long queries");

    // Nothing in the service counts the calls (no CommandTransaction.WatchOutgoingCalls): the cause is not known.
    public static readonly Action<ILogger, string, long, long, Exception?> SlowCallsNotCounted =
        LoggerMessage.Define<string, long, long>(LogLevel.Warning, new EventId(1102, nameof(Slow)),
            "{Request} held its transaction for {ElapsedMs} ms, longer than {ThresholdMs} ms: its database connection was " +
            "busy all that time. HTTP calls are not counted in this service (AddKotoObservability counts those through " +
            "IHttpClientFactory), so the cause is not known: a call to another system inside the command, a wait for rows " +
            "or a long query");

    // A slow attempt that ended in a lost race: the time went into waiting for a row another command held.
    [LoggerMessage(EventId = 1103, Level = LogLevel.Warning,
        Message = "{Request} held its transaction for {ElapsedMs} ms, longer than {ThresholdMs} ms, and lost the race ({Race}): " +
                  "it waited for a row lock. Commands that change the same aggregates at the same time wait for each other's " +
                  "rows; a deadlock costs the database's deadlock_timeout")]
    public static partial void WaitedForARow(ILogger logger, string request, long elapsedMs, long thresholdMs, string race);

    // The attempts ran out: the command answers 409. Once per request, without a stack trace.
    [LoggerMessage(EventId = 1104, Level = LogLevel.Warning,
        Message = "{Request} lost the race {Attempts} times ({Race}) and gave up: {Advice}")]
    public static partial void GaveUp(ILogger logger, string request, int attempts, string race, string advice);
}

/// <summary>Settings of <see cref="TransactionBehavior{TRequest,TResponse}"/>; registered by <c>AddTransactionBehavior(maxAttempts)</c>.</summary>
public sealed class TransactionBehaviorOptions
{
    internal static readonly TransactionBehaviorOptions Default = new();

    /// <summary>
    /// How many times a command runs when it keeps losing write conflicts, the first run included. Default: 5 — enough
    /// for a command over one aggregate under load; a command over aggregates other commands change at the same time
    /// locks them (<c>LockAsync</c>) instead of repeating more, since every repeat adds load to a database that is
    /// already busy. <c>1</c> turns repeating off: the first conflict is answered with the error.
    /// </summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>
    /// A transaction held longer than this is logged at <c>Warning</c> (<c>koto.transaction.duration</c> records every
    /// one). Default: 500 ms — a command that reads and writes a few rows holds its transaction for a few milliseconds
    /// to a few tens of them, while a call to another system inside it takes hundreds; and at 500 ms per command the
    /// default Npgsql pool of 100 connections serves at most 200 commands a second. <see cref="Timeout.InfiniteTimeSpan"/>
    /// turns the warning off.
    /// </summary>
    public TimeSpan SlowTransactionThreshold { get; init; } = TimeSpan.FromMilliseconds(500);
}
