using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// The one road for a rule over two aggregates (ADR-036): aggregate A changed and raised <typeparamref name="TEvent"/>;
/// this handler says which command changes aggregate B, and what undoes A's change when B refuses.
/// <code>
/// public sealed class CreditTheRecipient : DomainEventHandler&lt;PointsSent&gt;
/// {
///     protected override ICommand Then(PointsSent sent) =&gt;
///         new ReceivePoints(sent.TransferId, sent.To, sent.Points);
///
///     protected override ICommand? IfRefused(PointsSent sent, IReadOnlyList&lt;EnrichedError&gt; errors) =&gt;
///         new ReturnPoints(sent.TransferId, sent.From, sent.Points);
/// }
/// </code>
/// The class needs no constructor and no name convention: Wolverine finds it in the assemblies passed to
/// <c>UseKotoInProcessMessaging</c> / <c>UseKotoKafka</c> and gives it its dependencies.
/// <para>What the base class does with each event:</para>
/// <list type="number">
///   <item>Claims the pair (handler, <see cref="IDomainEvent.EventId"/>) in the <see cref="IProcessedMessageStore"/> that
///   integration event consumers use: a copy of an event this handler has already handled is skipped, a copy that arrives
///   while another is in progress is retried later. The durable queue delivers at least once (a restart, a node that
///   died before acknowledging); the claim makes the reaction happen once.</item>
///   <item>Sends <see cref="Then"/> through <see cref="ICqrsDispatcher"/>: validation, the unit of work, the commit, the
///   repeat after a write conflict — the same pipeline as any command, in a scope of its own.</item>
///   <item>When the command is refused (a failed result), sends the command <see cref="IfRefused"/> gives — the
///   compensation, through the same pipeline. A refusal without a compensation, a compensation that is refused, and a
///   command that kept losing write conflicts (<c>general.aggregate.conflict</c>) throw: Wolverine retries the event
///   and moves it to the dead letter queue after the last attempt, so nothing is dropped without a trace.</item>
///   <item>Marks the event handled in the transaction of the command when the unit of work has one the store can write in
///   (EF Core and the Postgres store on one database): the reaction and the mark commit together. Otherwise the mark follows
///   the commit. The claim belongs to the envelope being handled and is renewed while the reaction runs; any failure
///   releases it, so the retry runs again.</item>
/// </list>
/// <para>
/// The key includes the handler's full type name: renaming or moving the class starts its deduplication over. When the mark
/// follows the commit (no transaction the store can write in: Marten, the in-memory store), a process that dies in
/// between leaves a claim that expires (<see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>) and the event is
/// handled again.
/// </para>
/// </summary>
/// <typeparam name="TEvent">The domain event raised by the first aggregate.</typeparam>
public abstract class DomainEventHandler<TEvent> : IWolverineHandler
    where TEvent : IDomainEvent
{
    private static readonly string EventType = typeof(TEvent).Name;

    /// <summary>The command that changes the second aggregate in reaction to <paramref name="domainEvent"/>.</summary>
    protected abstract ICommand Then(TEvent domainEvent);

    /// <summary>
    /// The command that undoes the first aggregate's change when <see cref="Then"/> is refused with
    /// <paramref name="errors"/>; <c>null</c> when a refusal cannot happen or has no business answer (the event then
    /// ends in the dead letter queue). Not called for <c>general.aggregate.conflict</c>: that is retried.
    /// </summary>
    protected virtual ICommand? IfRefused(TEvent domainEvent, IReadOnlyList<EnrichedError> errors) => null;

    /// <summary>Called by Wolverine for every delivery of <typeparamref name="TEvent"/>.</summary>
    public async Task HandleAsync(
        TEvent domainEvent,
        IMessageContext context,
        ICqrsDispatcher dispatcher,
        IProcessedMessageStore store,
        ILogger<DomainEventHandler<TEvent>> logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);

        var handler = GetType().FullName ?? GetType().Name;
        var envelope = context.Envelope
            ?? throw new InvalidOperationException($"{handler} handles {EventType} only as an incoming message.");
        WolverineCorrelation.Adopt(envelope.CorrelationId);
        var eventId = domainEvent.EventId;
        // The copy being handled: Wolverine runs the attempts of one envelope one after another, so its own earlier
        // claim is taken over at once, and a claim of another copy blocks this one (ADR-037).
        var holder = envelope.Id;

        switch (await store.TryClaimAsync(handler, eventId, holder, ct).ConfigureAwait(false))
        {
            case MessageClaim.AlreadyProcessed:
                DomainEventHandlerLog.Duplicate(logger, EventType, eventId, handler);
                DomainEventHandlerTelemetry.Handled(handler, EventType, "duplicate");
                return;
            case MessageClaim.InProgress:
                DomainEventHandlerLog.InProgress(logger, EventType, eventId, handler);
                DomainEventHandlerTelemetry.Handled(handler, EventType, "in-progress");
                throw new MessageInProgressException(handler, eventId);
        }

        Reaction reaction;
        try
        {
            var renewal = new ClaimRenewal(store, handler, EventType, eventId, holder, logger);
            await using (renewal.ConfigureAwait(false))
                reaction = await ReactAsync(domainEvent, dispatcher, logger, handler, holder, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nothing was committed: the next attempt must be able to claim the event again.
            await ReleaseAsync(store, handler, eventId, holder, logger).ConfigureAwait(false);
            DomainEventHandlerLog.Failed(logger, ex, EventType, eventId, handler);
            DomainEventHandlerTelemetry.Handled(handler, EventType, "exception");
            throw;
        }

        if (!reaction.MarkedWithTheCommit)
            await CompleteAfterTheCommitAsync(store, handler, eventId, holder, logger).ConfigureAwait(false);
        DomainEventHandlerTelemetry.Handled(handler, EventType, reaction.Outcome);
    }

    private readonly record struct Reaction(string Outcome, bool MarkedWithTheCommit);

    private async Task<Reaction> ReactAsync(
        TEvent domainEvent, ICqrsDispatcher dispatcher, ILogger logger, string handler, Guid holder, CancellationToken ct)
    {
        var command = Then(domainEvent) ?? throw new InvalidOperationException(
            $"{handler}.Then returned no command for {EventType}.");
        var result = await dispatcher.SendAsync(new DomainEventReaction(command, handler, domainEvent.EventId, holder), ct)
            .ConfigureAwait(false);
        if (result.IsSuccess)
        {
            DomainEventHandlerLog.Handled(logger, EventType, domainEvent.EventId, handler, command.GetType().Name);
            return new Reaction("success", result.Value);
        }

        if (IsConflict(result.Errors))
            throw new DomainEventRefusedException(handler, domainEvent.EventId, command, result.Errors, compensation: null);

        var compensation = IfRefused(domainEvent, result.Errors)
            ?? throw new DomainEventRefusedException(handler, domainEvent.EventId, command, result.Errors, compensation: null);

        var compensated = await dispatcher.SendAsync(
            new DomainEventReaction(compensation, handler, domainEvent.EventId, holder), ct).ConfigureAwait(false);
        if (compensated.IsFailure)
            throw new DomainEventRefusedException(handler, domainEvent.EventId, compensation, compensated.Errors, compensation);

        DomainEventHandlerLog.Compensated(
            logger, EventType, domainEvent.EventId, handler, command.GetType().Name, result.Errors[0].Code,
            compensation.GetType().Name);
        return new Reaction("compensated", compensated.Value);
    }

    // No transaction the store could write in (Marten, the in-memory store, a service without TransactionBehavior):
    // the mark follows the commit. A mark that cannot be written must not fail the event, or the retry would repeat the
    // committed reaction: a few attempts, then an error in the log; the claim expires on its own.
    private static async Task CompleteAfterTheCommitAsync(
        IProcessedMessageStore store, string handler, Guid eventId, Guid holder, ILogger logger)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await store.CompleteAsync(handler, eventId, holder, CancellationToken.None).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA1031 // The reaction is committed: the event must not fail now.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (attempt >= 3)
                {
                    DomainEventHandlerLog.CompletionFailed(logger, ex, EventType, eventId, handler);
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    // The failure of the reaction is what Wolverine must see; a release that fails is only logged (the next attempt of
    // this copy takes its claim over anyway).
    private static async Task ReleaseAsync(IProcessedMessageStore store, string handler, Guid eventId, Guid holder, ILogger logger)
    {
        try
        {
            await store.ReleaseAsync(handler, eventId, holder, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Logged; the original exception goes on.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            DomainEventHandlerLog.ReleaseFailed(logger, ex, EventType, eventId, handler);
        }
    }

    private static bool IsConflict(IReadOnlyList<EnrichedError> errors) =>
        errors.Any(e => e.Code == ConflictCode);

    private static readonly string ConflictCode = new AggregateConflict(0).Code;
}
