using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;
using Envelope = Wolverine.Envelope;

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
///   <item>Completes the claim after the commit; any failure before it releases the claim, so the retry runs again.</item>
/// </list>
/// <para>
/// The key includes the handler's full type name: renaming or moving the class starts its deduplication over. A process
/// that dies between the command's commit and the completion leaves a claim that expires
/// (<see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>); the event is then handled again — the at-least-once
/// window of <see cref="IntegrationEventConsumerBase{TEvent}"/>.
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
        Envelope envelope,
        ICqrsDispatcher dispatcher,
        IProcessedMessageStore store,
        ILogger<DomainEventHandler<TEvent>> logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);

        WolverineCorrelation.Adopt(envelope.CorrelationId);
        var handler = GetType().FullName ?? GetType().Name;
        var eventId = domainEvent.EventId;

        switch (await store.TryClaimAsync(handler, eventId, ct).ConfigureAwait(false))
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

        string outcome;
        try
        {
            outcome = await ReactAsync(domainEvent, dispatcher, logger, handler, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nothing was committed: the next attempt must be able to claim the event again. Not the caller's token:
            // the release must happen even when the host is stopping.
            await store.ReleaseAsync(handler, eventId, CancellationToken.None).ConfigureAwait(false);
            DomainEventHandlerLog.Failed(logger, ex, EventType, eventId, handler);
            DomainEventHandlerTelemetry.Handled(handler, EventType, "exception");
            throw;
        }

        try
        {
            await store.CompleteAsync(handler, eventId, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The reaction is committed: a retry would repeat it, so the event must not fail now.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // The claim expires on its own; until then copies are retried, after it a copy repeats the reaction.
            DomainEventHandlerLog.CompletionFailed(logger, ex, EventType, eventId, handler);
        }

        DomainEventHandlerTelemetry.Handled(handler, EventType, outcome);
    }

    private async Task<string> ReactAsync(
        TEvent domainEvent, ICqrsDispatcher dispatcher, ILogger logger, string handler, CancellationToken ct)
    {
        var command = Then(domainEvent) ?? throw new InvalidOperationException(
            $"{handler}.Then returned no command for {EventType}.");
        var result = await dispatcher.SendAsync(command, ct).ConfigureAwait(false);
        if (result.IsSuccess)
        {
            DomainEventHandlerLog.Handled(logger, EventType, domainEvent.EventId, handler, command.GetType().Name);
            return "success";
        }

        if (IsConflict(result.Errors))
            throw new DomainEventRefusedException(handler, domainEvent.EventId, command, result.Errors, compensation: null);

        var compensation = IfRefused(domainEvent, result.Errors)
            ?? throw new DomainEventRefusedException(handler, domainEvent.EventId, command, result.Errors, compensation: null);

        var compensated = await dispatcher.SendAsync(compensation, ct).ConfigureAwait(false);
        if (compensated.IsFailure)
            throw new DomainEventRefusedException(handler, domainEvent.EventId, compensation, compensated.Errors, compensation);

        DomainEventHandlerLog.Compensated(
            logger, EventType, domainEvent.EventId, handler, command.GetType().Name, result.Errors[0].Code,
            compensation.GetType().Name);
        return "compensated";
    }

    private static bool IsConflict(IReadOnlyList<EnrichedError> errors) =>
        errors.Any(e => e.Code == ConflictCode);

    private static readonly string ConflictCode = new AggregateConflict(0).Code;
}
