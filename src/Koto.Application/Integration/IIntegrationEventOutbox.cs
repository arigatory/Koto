namespace Koto.Application;

/// <summary>
/// A unit of work that carries integration events to the broker with its commit — the transactional outbox
/// (ADR-030). <see cref="IIntegrationEventPublisher"/> hands every event to the current scope's
/// <see cref="IUnitOfWork"/> through this interface: the event is written in the commit's transaction and sent after
/// it, and a rollback (or a scope that never commits) drops it together with the changes it describes.
/// Implemented by <c>EfCoreUnitOfWork</c> and <c>MartenUnitOfWork</c>.
/// </summary>
public interface IIntegrationEventOutbox
{
    /// <summary>Holds <paramref name="integrationEvent"/> until the next successful commit of this unit of work.</summary>
    void Enqueue(IIntegrationEvent integrationEvent);
}
