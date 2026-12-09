namespace Koto.Application;

/// <summary>
/// Publishes integration events to the message broker (e.g. Kafka via Wolverine) through the transactional outbox:
/// the event is handed to the current <see cref="IUnitOfWork"/> (<see cref="IIntegrationEventOutbox"/>), leaves with
/// its commit and is dropped by a rollback (ADR-030). Implemented by <c>Koto.Messaging.Wolverine</c>.
/// </summary>
public interface IIntegrationEventPublisher
{
    /// <summary>
    /// Hands <paramref name="integrationEvent"/> to the current unit of work; it is sent after the next successful commit.
    /// Throws <see cref="InvalidOperationException"/> when the scope has no unit of work that can carry it.
    /// </summary>
    Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken ct = default);
}
