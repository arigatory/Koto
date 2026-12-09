using Koto.Application;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Base class for integration event consumers: idempotency per consumer, correlation from the incoming envelope,
/// logging and metrics. An exception from <see cref="ConsumeAsync"/> goes to Wolverine's retry policy and, after the
/// last attempt, to the dead letter queue.
/// </summary>
/// <remarks>
/// <para>
/// Idempotency key: <c>(consumer type, EventId)</c>. The consumer claims the event before <see cref="ConsumeAsync"/>
/// (atomically: of two parallel copies one wins), completes it after, and releases it on an exception so the retry
/// runs again. A copy that arrives while another copy is in progress throws <see cref="MessageInProgressException"/>
/// and is retried. The guarantee is still at-least-once: when the process dies after the work and before the
/// completion, the claim expires (<see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>) and the event is
/// processed again. Work that must happen exactly once needs a business key with a unique constraint in the
/// consumer's own storage.
/// </para>
/// <para>
/// The key includes the consumer's full type name: renaming or moving the class starts its deduplication over.
/// </para>
/// </remarks>
/// <typeparam name="TEvent">The integration event type to handle.</typeparam>
public abstract class IntegrationEventConsumerBase<TEvent>
    where TEvent : IIntegrationEvent
{
    private static readonly string _eventType = typeof(TEvent).Name;

    private readonly IProcessedMessageStore _store;
    private readonly ILogger _logger;
    private readonly string _consumer;

    /// <summary>Initializes a new consumer with the required dependencies.</summary>
    protected IntegrationEventConsumerBase(
        IProcessedMessageStore store,
        ILogger<IntegrationEventConsumerBase<TEvent>> logger)
    {
        _store = store;
        _logger = logger;
        _consumer = GetType().FullName ?? GetType().Name;
    }

    /// <summary>
    /// Wolverine-discovered handler method: claims the event for this consumer, delegates to
    /// <see cref="ConsumeAsync"/>, then completes the claim (or releases it and re-throws on failure).
    /// </summary>
    public async Task HandleAsync(TEvent @event, Envelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(envelope);

        // The envelope carries what the producer sent (Kafka header `correlation-id`); the event body is the fallback.
        WolverineCorrelation.Adopt(envelope.CorrelationId ?? @event.CorrelationId);
        var eventId = @event.EventId;

        switch (await _store.TryClaimAsync(_consumer, eventId, ct).ConfigureAwait(false))
        {
            case MessageClaim.AlreadyProcessed:
                ConsumerLog.Duplicate(_logger, _eventType, eventId, _consumer);
                ConsumerTelemetry.Duplicate(_consumer, _eventType);
                return;
            case MessageClaim.InProgress:
                ConsumerLog.InProgress(_logger, _eventType, eventId, _consumer);
                ConsumerTelemetry.Consumed(_consumer, _eventType, "in-progress");
                throw new MessageInProgressException(_consumer, eventId);
        }

        try
        {
            ConsumerLog.Handling(_logger, _eventType, eventId, _consumer);
            await ConsumeAsync(@event, ct).ConfigureAwait(false);
            await _store.CompleteAsync(_consumer, eventId, CancellationToken.None).ConfigureAwait(false);
            ConsumerLog.Handled(_logger, _eventType, eventId, _consumer);
            ConsumerTelemetry.Consumed(_consumer, _eventType, "success");
        }
        catch (Exception ex)
        {
            // Not the caller's token: the release must happen even when the host is stopping.
            await _store.ReleaseAsync(_consumer, eventId, CancellationToken.None).ConfigureAwait(false);
            ConsumerLog.Failed(_logger, ex, _eventType, eventId, _consumer);
            ConsumerTelemetry.Consumed(_consumer, _eventType, "exception");
            throw; // Wolverine retries, then moves the message to the dead letter queue
        }
    }

    /// <summary>Implement domain-specific handling for <paramref name="event"/>.</summary>
    protected abstract Task ConsumeAsync(TEvent @event, CancellationToken ct);
}
