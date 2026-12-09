namespace Koto.Application;

/// <summary>
/// Marks an event that crosses a service boundary (published to Kafka / message broker).
/// Integration events are versioned public contracts — never change them in a
/// backward-incompatible way without creating a new version.
/// </summary>
public interface IIntegrationEvent
{
    /// <summary>
    /// Unique identifier for this event instance. Must survive serialization round-trips —
    /// consumers rely on it for idempotency/deduplication.
    /// </summary>
    Guid EventId { get; }

    /// <summary>When the event occurred, as the producer's clock (<c>TimeProvider</c>) saw it. Survives serialization round-trips.</summary>
    DateTimeOffset OccurredAt { get; }

    /// <summary>Optional correlation ID for distributed tracing.</summary>
    string? CorrelationId { get; }

    /// <summary>
    /// The key that keeps related events in order — usually the id of the aggregate. On Kafka it becomes the message
    /// key, so events with one key land on one partition and are consumed in order. It is not part of the JSON body.
    /// <c>null</c>: the event goes out without a key and has no order relative to others.
    /// </summary>
    string? PartitionKey { get; }
}
