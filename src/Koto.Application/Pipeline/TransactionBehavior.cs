using System.Reflection;
using System.Runtime.ExceptionServices;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Pipeline behavior that wraps commands in a unit of work (<see cref="IUnitOfWork"/>).
/// Queries (<see cref="IQuery{TResult}"/>) and commands marked with
/// <see cref="INonTransactionalCommand"/> are passed through unchanged.
/// Commits on a successful result; rolls back on a failure result or a thrown exception. A command
/// dispatched from inside another command's handler joins the ambient unit of work (when
/// <see cref="IUnitOfWork.HasActiveTransaction"/> reports one): the outermost command owns the commit/rollback.
/// <para>
/// A write conflict is a value, not a crash (ADR-029). When the command loses a race to another request,
/// the owner of the transaction rolls back and runs the whole command again in a <b>new DI scope</b>
/// (fresh <c>DbContext</c>, fresh aggregates), up to <see cref="TransactionBehaviorOptions.MaxAttempts"/> times.
/// Recognised anywhere in the exception chain:
/// <list type="bullet">
///   <item><c>System.Data.DBConcurrencyException</c> (optimistic concurrency: EF Core and Marten units of work throw it),
///   or a <c>DbException</c> with SQLSTATE <c>40001</c> (serialization failure) or <c>40P01</c> (deadlock):
///   when the attempts run out, the result is <see cref="AggregateConflict"/> (<c>general.aggregate.conflict</c>, 409);</item>
///   <item>a <c>DbException</c> with SQLSTATE <c>23505</c> (unique violation): repeated as well, because on the
///   next attempt the handler usually sees the row that won and answers in domain terms; when the attempts run out,
///   <see cref="AggregateAlreadyExists"/> (<c>general.aggregate.already-exists</c>, 409).</item>
/// </list>
/// Any other exception is rethrown unchanged after the rollback.
/// </para>
/// </summary>
/// <typeparam name="TRequest">The command or query type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public sealed class TransactionBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
{
    private static readonly bool IsCommand =
        typeof(ICommandBase).IsAssignableFrom(typeof(TRequest))
        && !typeof(INonTransactionalCommand).IsAssignableFrom(typeof(TRequest));

    // Set while the owner runs one more attempt in a new scope: the behavior of that scope makes a single
    // attempt and hands a conflict back to the owner instead of starting a loop of its own.
    private static readonly AsyncLocal<bool> RepeatedByOwner = new();

    private readonly IUnitOfWork _uow;
    private readonly IServiceScopeFactory _scopes;
    private readonly int _maxAttempts;

    /// <summary>Initializes the behavior.</summary>
    /// <param name="uow">The unit of work of the current scope.</param>
    /// <param name="scopes">Creates the scope for each repeated attempt.</param>
    /// <param name="options">Number of attempts; <c>AddTransactionBehavior(maxAttempts)</c> registers it. Default: 3.</param>
    public TransactionBehavior(IUnitOfWork uow, IServiceScopeFactory scopes, TransactionBehaviorOptions? options = null)
    {
        _uow = uow;
        _scopes = scopes;
        _maxAttempts = (options ?? TransactionBehaviorOptions.Default).MaxAttempts;
    }

    /// <inheritdoc/>
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(next);

        if (!IsCommand)
            return await next().ConfigureAwait(false);

        // Nested dispatch: the outermost command already owns the unit of work — join it.
        // A conflict goes up to the owner, which repeats the whole command.
        if (_uow.HasActiveTransaction)
            return await next().ConfigureAwait(false);

        if (RepeatedByOwner.Value)
            return await RunOnceAsync(next, ct).ConfigureAwait(false);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return attempt == 1
                    ? await RunOnceAsync(next, ct).ConfigureAwait(false)
                    : await RunInNewScopeAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (Classify(ex) is { } conflict)
            {
                if (attempt >= _maxAttempts)
                    return Failure(conflict, attempt, ex);

                await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<TResponse> RunOnceAsync(Func<Task<TResponse>> next, CancellationToken ct)
    {
        await _uow.BeginTransactionAsync(ct).ConfigureAwait(false);
        TResponse response;
        try
        {
            response = await next().ConfigureAwait(false);
            if (response is IResultBase { IsFailure: true })
            {
                // A domain failure discards the tracked mutations instead of committing them.
                await _uow.RollbackAsync(ct).ConfigureAwait(false);
                return response;
            }

            await _uow.CommitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception cause)
        {
            await RollbackKeepingTheCauseAsync(cause).ConfigureAwait(false);
            throw;
        }

        return response;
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

    private async Task<TResponse> RunInNewScopeAsync(TRequest request, CancellationToken ct)
    {
        var scope = _scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            var previous = RepeatedByOwner.Value;
            RepeatedByOwner.Value = true;
            try
            {
                return await Resend(dispatcher, request, ct).ConfigureAwait(false);
            }
            finally
            {
                RepeatedByOwner.Value = previous;
            }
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
                    case "40001" or "40P01":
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

    // ── Typed access to the dispatcher and the result factory, built once per closed type ──

    private static readonly Func<IReadOnlyList<EnrichedError>, TResponse>? FromErrors = BuildFromErrors();

    private static readonly Func<ICqrsDispatcher, TRequest, CancellationToken, Task<TResponse>> Resend = BuildResend();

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

    private static Func<ICqrsDispatcher, TRequest, CancellationToken, Task<TResponse>> BuildResend()
    {
        if (!IsCommand)
            return (_, _, _) => throw new InvalidOperationException("Only commands are repeated.");

        if (typeof(TResponse) == typeof(AppResult) && typeof(ICommand).IsAssignableFrom(typeof(TRequest)))
            return async (dispatcher, request, ct) =>
                (TResponse)(object)await dispatcher.SendAsync((ICommand)request!, ct).ConfigureAwait(false);

        var commandInterface = typeof(TRequest).GetInterfaces()
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>));
        if (commandInterface is null
            || typeof(TResponse) != typeof(AppResult<>).MakeGenericType(commandInterface.GetGenericArguments()[0]))
            return (_, _, _) => throw new InvalidOperationException(
                $"{typeof(TRequest).Name} cannot be dispatched again: it is not an ICommand or ICommand<T> with an AppResult response.");

        return typeof(TransactionBehaviorReflection)
            .GetMethod(nameof(TransactionBehaviorReflection.Send), BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(TRequest), commandInterface.GetGenericArguments()[0], typeof(TResponse))
            .CreateDelegate<Func<ICqrsDispatcher, TRequest, CancellationToken, Task<TResponse>>>();
    }
}

/// <summary>Generic helpers that <see cref="TransactionBehavior{TRequest,TResponse}"/> closes once per type.</summary>
internal static class TransactionBehaviorReflection
{
    internal static TResult FromErrors<TResult>(IReadOnlyList<EnrichedError> errors)
        where TResult : IResultBase, IAppResultFactory<TResult> =>
        TResult.FromErrors(errors);

    internal static async Task<TResponse> Send<TRequest, TValue, TResponse>(
        ICqrsDispatcher dispatcher, TRequest request, CancellationToken ct)
        where TRequest : ICommand<TValue>
    {
        AppResult<TValue> result = await dispatcher.SendAsync(request, ct).ConfigureAwait(false);
        return (TResponse)(object)result;
    }
}

/// <summary>Settings of <see cref="TransactionBehavior{TRequest,TResponse}"/>; registered by <c>AddTransactionBehavior(maxAttempts)</c>.</summary>
public sealed class TransactionBehaviorOptions
{
    internal static readonly TransactionBehaviorOptions Default = new();

    /// <summary>
    /// How many times a command runs when it keeps losing write conflicts, the first run included. Default: 3.
    /// <c>1</c> turns repeating off: the first conflict is answered with the error.
    /// </summary>
    public int MaxAttempts { get; init; } = 3;
}
