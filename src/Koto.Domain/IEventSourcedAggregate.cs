namespace Koto.Domain;

/// <summary>
/// Non-generic view of an event-sourced aggregate: lets persistence collect and clear its uncommitted
/// events without knowing the identifier type. Implemented by <see cref="EventSourcedAggregateRoot{TId}"/>.
/// </summary>
public interface IEventSourcedAggregate
{
    /// <summary>Events raised since the last <see cref="ClearUncommittedEvents"/> call, waiting to be persisted.</summary>
    IReadOnlyList<IDomainEvent> UncommittedEvents { get; }

    /// <summary>Clears the uncommitted events; called after they have been persisted.</summary>
    void ClearUncommittedEvents();
}
