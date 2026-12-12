using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Base class for integration event consumers: the event becomes one command (<see cref="ToCommandAsync"/>), sent
/// through <see cref="ICqrsDispatcher"/> like a request (validation, transaction, repeat on conflict, domain event
/// handlers), and the event is consumed once per consumer (ADR-031, ADR-042). Correlation comes from the incoming message.
/// <code>
/// public sealed class CreditOnTransfer(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
///     ILogger&lt;IntegrationEventConsumerBase&lt;PointsTransferredV1&gt;&gt; logger)
///     : IntegrationEventConsumerBase&lt;PointsTransferredV1&gt;(dispatcher, store, logger)
/// {
///     protected override ValueTask&lt;ICommandBase&gt; ToCommandAsync(PointsTransferredV1 transfer, CancellationToken ct) =&gt;
///         new(new CreditPointsCommand(transfer.To, transfer.Points));
/// }
/// </code>
/// A call to another system whose outcome the service stores (a hold in a wallet) belongs in
/// <see cref="ToCommandAsync"/>, before the command and outside its transaction: the call carries the event's id as
/// its idempotency key, and the command records the outcome (confirm or refuse).
/// <code>
/// protected override async ValueTask&lt;ICommandBase&gt; ToCommandAsync(HoldRequestedV1 requested, CancellationToken ct)
/// {
///     var hold = await wallet.HoldAsync(requested.ParticipationId, requested.Amount, ct);
///     return hold.IsSuccess ? new ConfirmHold(requested.ParticipationId) : new RefuseHold(requested.ParticipationId, hold.FirstError);
/// }
/// </code>
/// </summary>
/// <remarks>
/// <para>
/// Idempotency key: <c>(consumer type, EventId)</c>. The consumer claims the event before <see cref="ToCommandAsync"/>
/// (atomically: of two parallel copies one wins, the other waits for it), renews the claim while the call and the
/// command run, and marks the event
/// consumed <b>in the transaction of the command</b>, right before it commits: the work and the mark commit together, and
/// a commit that fails leaves the event unconsumed for Wolverine's retry. Exactly once with respect to the database,
/// the same for EF Core and Marten. With the in-memory store the mark is written after the commit (at least once).
/// The mark is never written before the commit.
/// </para>
/// <para>
/// One unit of work per message: while the consumer handles the event, only an attempt of its command commits. Any
/// other commit of a unit of work in the consumer's flow throws <see cref="InvalidOperationException"/> before it
/// writes anything — a command sent from <see cref="ToCommandAsync"/>, a pipeline behavior that commits in a scope of
/// its own before <c>TransactionBehavior</c> (an audit row): it would carry the mark away without the work. Such a
/// write belongs to the command: a domain event handler writes it in the command's transaction, and what must survive
/// a refusal is the command's outcome.
/// </para>
/// <para>
/// A command that refuses (a failed result) is an answer, not a failure: the event is marked consumed, the refusal is
/// logged at <c>Warning</c> and the message is not retried. A command that gave up on write conflicts
/// (<c>general.aggregate.conflict</c>), or a refusal <see cref="IsTooEarly"/> recognises, did not answer: the event is
/// retried like after an exception, and each such attempt is logged at <c>Warning</c> without a stack trace. An
/// exception releases the claim, is logged once at <c>Error</c> (by <c>LoggingBehavior</c> when it came out of a
/// pipeline that has one, by the consumer otherwise) and goes to Wolverine's retry policy and, after the last attempt,
/// to the dead letter queue.
/// </para>
/// <para>
/// The key includes the consumer's full type name: renaming or moving the class starts its deduplication over. Any name
/// will do: Wolverine finds a public class derived from this base in the assemblies it scans (<see cref="IWolverineHandler"/>),
/// with or without the <c>Consumer</c> suffix.
/// </para>
/// </remarks>
/// <typeparam name="TEvent">The integration event type to handle.</typeparam>
public abstract class IntegrationEventConsumerBase<TEvent> : IWolverineHandler
    where TEvent : IIntegrationEvent
{
    private static readonly string _eventType = typeof(TEvent).Name;

    // A copy that finds another copy at work waits for it this long, then hands the message back to Wolverine for later.
    private static readonly TimeSpan _longestWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _firstPause = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _longestPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _comeBackAfter = TimeSpan.FromSeconds(5);
    private const int CompletionAttempts = 3;
    private static readonly string ConflictCode = new AggregateConflict(0).Code;

    private readonly ICqrsDispatcher _dispatcher;
    private readonly IProcessedMessageStore _store;
    private readonly ILogger _logger;
    private readonly string _consumer;

    /// <summary>Initializes a new consumer with the required dependencies.</summary>
    protected IntegrationEventConsumerBase(
        ICqrsDispatcher dispatcher,
        IProcessedMessageStore store,
        ILogger<IntegrationEventConsumerBase<TEvent>> logger)
    {
        _dispatcher = dispatcher;
        _store = store;
        _logger = logger;
        _consumer = GetType().FullName ?? GetType().Name;
    }

    /// <summary>
    /// The command this event asks the service to run. A call to another system goes here, before the command: the
    /// command's transaction is not open yet. Nothing here commits: a command sent from here instead of returned makes
    /// the commit throw, because the event would be marked consumed by neither of them.
    /// </summary>
    /// <param name="event">The event.</param>
    /// <param name="ct">Cancelled when the host stops.</param>
    protected abstract ValueTask<ICommandBase> ToCommandAsync(TEvent @event, CancellationToken ct);

    /// <summary>
    /// Whether the command's refusal means "too early": the event came before its prerequisite (the order it pays has
    /// not arrived yet). Then the event is retried by Wolverine's policy, ending in the dead letter queue if the
    /// prerequisite never comes, and no mark is written. By default every refusal is final.
    /// </summary>
    /// <param name="errors">The command's errors, as the domain raised them.</param>
    protected virtual bool IsTooEarly(IReadOnlyList<Error> errors) => false;

    /// <summary>
    /// Wolverine-discovered handler method: claims the event for this consumer, sends its command, and marks the event
    /// consumed in the command's transaction (or releases the claim and re-throws on an exception).
    /// </summary>
    public async Task HandleAsync(TEvent @event, IMessageContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(context);
        var envelope = context.Envelope
            ?? throw new InvalidOperationException($"{_consumer} handles {_eventType} only as an incoming message.");

        // The producer's correlation travels in the message headers (Kafka `correlation-id`).
        WolverineCorrelation.Adopt(envelope.CorrelationId);

        // The consumer logs its failed attempts itself; Wolverine logs them at Debug (ConsumerFailureLog): "not answered
        // yet" is routine and must not look like an error, an exception is an error, logged once — by LoggingBehavior
        // when the command's pipeline has one and the exception came through it, by the consumer otherwise.
        try
        {
            await HandleAsync(@event, context, envelope.Id, ct).ConfigureAwait(false);
        }
        catch (NotAnsweredYetException)
        {
            throw;
        }
        catch (Exception ex) when (LoggingBehavior.HasLogged(ex))
        {
            ConsumerLog.FailedInTheCommand(_logger, _eventType, @event.EventId, _consumer, envelope.Attempts);
            throw;
        }
        catch (Exception ex)
        {
            ConsumerLog.Failed(_logger, ex, _eventType, @event.EventId, _consumer, envelope.Attempts);
            throw;
        }
    }

    private async Task HandleAsync(TEvent @event, IMessageContext context, Guid holder, CancellationToken ct)
    {
        var eventId = @event.EventId;

        switch (await ClaimAsync(eventId, holder, ct).ConfigureAwait(false))
        {
            case MessageClaim.AlreadyProcessed:
                return;
            case MessageClaim.InProgress:
                // Another copy still works on it: this one comes back later, without an error in the log.
                ConsumerLog.InProgress(_logger, _eventType, eventId, _consumer);
                ConsumerTelemetry.Consumed(_consumer, _eventType, "in-progress");
                await context.ReScheduleCurrentAsync(DateTimeOffset.UtcNow + _comeBackAfter).ConfigureAwait(false);
                return;
        }

        IResultBase result;
        var mark = new ConsumedMessageMark.Pending(_store, _consumer, eventId, holder);
        try
        {
            ConsumerLog.Handling(_logger, _eventType, eventId, _consumer);
            var renewal = new ClaimRenewal(_store, _consumer, _eventType, eventId, holder, _logger);
            await using (renewal.ConfigureAwait(false))
            {
                var command = await ConsumedMessageMark.WhileComputing(_consumer, () => ToCommandAsync(@event, ct)).ConfigureAwait(false);
                // The mark enters the flow only now: an attempt of the command it rides with is the only commit of
                // this message, any other commit in the flow throws.
                result = await ConsumedMessageMark.WhileSending(mark, () => SendAsync(command, ct)).ConfigureAwait(false);
            }

            // A command that kept losing write races gave up, and "too early" is not an answer yet: either way the event
            // goes back to Wolverine's retry policy (dead letter queue after the last attempt), without a mark.
            var errors = result.Errors.Select(e => e is EnrichedError enriched ? enriched.Inner : e).ToList();
            if (errors.Any(e => e.Code == ConflictCode) || (result.IsFailure && IsTooEarly(errors)))
            {
                var codes = string.Join(", ", errors.Select(e => e.Code));
                ConsumerLog.NotAnsweredYet(_logger, _eventType, eventId, _consumer, codes, context.Envelope?.Attempts ?? 0);
                throw new NotAnsweredYetException(
                    $"{_consumer}: the command for {_eventType} {eventId} did not answer yet ({codes}); the event will be retried.");
            }
        }
        catch (Exception)
        {
            await ReleaseAsync(eventId, holder).ConfigureAwait(false);
            ConsumerTelemetry.Consumed(_consumer, _eventType, "exception");
            throw; // Wolverine retries it, then moves the message to the dead letter queue
        }

        if (result.IsFailure)
            ConsumerLog.Refused(_logger, _eventType, eventId, _consumer, string.Join(", ", result.Errors.Select(e => e.Code)));
        // The command's transaction carried the mark when it committed; otherwise (a refusal, the in-memory store) the
        // mark is written now, after the commit.
        if (result.IsFailure || !mark.Written)
            await CompleteAfterTheCommitAsync(eventId, holder).ConfigureAwait(false);
        ConsumerLog.Handled(_logger, _eventType, eventId, _consumer);
        ConsumerTelemetry.Consumed(_consumer, _eventType, result.IsFailure ? "refused" : "success");
    }

    private Task<IResultBase> SendAsync(ICommandBase command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        return CommandSender.For(command.GetType())(_dispatcher, command, ct);
    }

    // Claimed: this copy does the work. AlreadyProcessed: skip it. InProgress: another copy is still at work after this
    // one waited for its outcome; a duplicate is the normal case, not an error for Wolverine's log.
    private async Task<MessageClaim> ClaimAsync(Guid eventId, Guid holder, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        var longestWait = _store.ClaimTimeout < _longestWait ? _store.ClaimTimeout : _longestWait;
        var pause = _firstPause;
        while (true)
        {
            var claim = await _store.TryClaimAsync(_consumer, eventId, holder, ct).ConfigureAwait(false);
            if (claim == MessageClaim.AlreadyProcessed)
            {
                ConsumerLog.Duplicate(_logger, _eventType, eventId, _consumer);
                ConsumerTelemetry.Duplicate(_consumer, _eventType);
            }

            if (claim != MessageClaim.InProgress || waited.Elapsed >= longestWait)
                return claim;

            ConsumerLog.Waiting(_logger, _eventType, eventId, _consumer);
            await Task.Delay(pause, ct).ConfigureAwait(false);
            pause = pause * 2 < _longestPause ? pause * 2 : _longestPause;
        }
    }

    private async Task CompleteAfterTheCommitAsync(Guid eventId, Guid holder)
    {
        // The work is done. A mark that cannot be written must not make Wolverine run the work again: a few attempts,
        // then an error in the log and an ordinary end of the message.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _store.CompleteAsync(_consumer, eventId, holder, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < CompletionAttempts)
            {
                ConsumerLog.CompletionRetried(_logger, ex, _eventType, eventId, _consumer, attempt);
                await Task.Delay(_firstPause * attempt, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ConsumerLog.CompletionFailed(_logger, ex, _eventType, eventId, _consumer);
                return;
            }
        }
    }

    // The exception of the work is what Wolverine must see; a release that fails is only logged (the next attempt of
    // this copy takes its claim over anyway, other copies wait for the claim to expire).
    private async Task ReleaseAsync(Guid eventId, Guid holder)
    {
        try
        {
            // Not the caller's token: the release must happen even when the host is stopping.
            await _store.ReleaseAsync(_consumer, eventId, holder, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConsumerLog.ReleaseFailed(_logger, ex, _eventType, eventId, _consumer);
        }
    }
}

/// <summary>The command of a consumer did not answer yet ("too early", or it gave up on write conflicts): retried, logged at Warning.</summary>
internal sealed class NotAnsweredYetException(string message) : Exception(message);

/// <summary>Sends a command of any shape through the dispatcher; one typed call per command type.</summary>
internal static class CommandSender
{
    private static readonly ConcurrentDictionary<Type, Func<ICqrsDispatcher, ICommandBase, CancellationToken, Task<IResultBase>>> Senders = new();

    public static Func<ICqrsDispatcher, ICommandBase, CancellationToken, Task<IResultBase>> For(Type commandType) =>
        Senders.GetOrAdd(commandType, static type =>
        {
            if (typeof(ICommand).IsAssignableFrom(type))
                return static async (dispatcher, command, ct) => await dispatcher.SendAsync((ICommand)command, ct).ConfigureAwait(false);

            var result = type.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(ICommand<>))
                ?.GetGenericArguments()[0]
                ?? throw new InvalidOperationException($"{type.Name} is neither ICommand nor ICommand<TResult>.");
            return typeof(CommandSender)
                .GetMethod(nameof(SendTyped), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(result)
                .CreateDelegate<Func<ICqrsDispatcher, ICommandBase, CancellationToken, Task<IResultBase>>>();
        });

    private static async Task<IResultBase> SendTyped<TResult>(ICqrsDispatcher dispatcher, ICommandBase command, CancellationToken ct) =>
        await dispatcher.SendAsync((ICommand<TResult>)command, ct).ConfigureAwait(false);
}

/// <summary>
/// Writes the mark "consumed" in the transaction of the consumer's command, right before it commits (ADR-042). The
/// consumer puts the pending mark into its flow while it sends the command; the unit of work of that command calls
/// this participant inside its transaction. No other unit of work commits in the consumer's flow
/// (<see cref="CommandTransaction.OnlyTheCommandCommits"/>): the transaction that reaches this participant is the one
/// of an attempt of the command. The mark ends with the sending: a task the command started and did not await keeps a
/// reference to it, and its later commits carry nothing.
/// </summary>
internal sealed class ConsumedMessageMark : ICommitParticipant
{
    private static readonly AsyncLocal<Pending?> Current = new();

    public static Task<IResultBase> WhileSending(Pending mark, Func<Task<IResultBase>> send) =>
        CommandTransaction.OnlyTheCommandCommits(mark.Consumer, commandSent: true, async () =>
        {
            // Set inside the step: seen by what the step awaits, gone when it returns.
            Current.Value = mark;
            try
            {
                return await send().ConfigureAwait(false);
            }
            finally
            {
                // A task the command started and did not await still holds the mark: its commits are not the message's.
                mark.Sent = true;
            }
        });

    public static Task<ICommandBase> WhileComputing(string consumer, Func<ValueTask<ICommandBase>> compute) =>
        CommandTransaction.OnlyTheCommandCommits(consumer, commandSent: false, async () =>
            await compute().ConfigureAwait(false)
            ?? throw new InvalidOperationException($"{consumer}.ToCommandAsync returned no command."));

    public async Task BeforeCommitAsync(object transaction, CancellationToken ct)
    {
        if (Current.Value is not { Sent: false } mark || transaction is not DbTransaction database)
            return;
        mark.Written = await mark.Store
            .TryCompleteInTransactionAsync(mark.Consumer, mark.MessageId, mark.Holder, database, ct)
            .ConfigureAwait(false);
    }

    /// <summary>The mark a consumer waits to write.</summary>
    internal sealed class Pending(IProcessedMessageStore store, string consumer, Guid messageId, Guid holder)
    {
        public IProcessedMessageStore Store { get; } = store;
        public string Consumer { get; } = consumer;
        public Guid MessageId { get; } = messageId;
        public Guid Holder { get; } = holder;

        /// <summary>Whether a transaction of the command carried the mark (set again by every commit that does).</summary>
        public bool Written { get; set; }

        /// <summary>The command was sent, whatever its end: no later commit carries the mark.</summary>
        public volatile bool Sent;
    }
}
