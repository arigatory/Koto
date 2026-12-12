namespace Koto.Domain;

/// <summary>
/// Base class for event-sourced aggregate roots. State changes are modelled exclusively
/// as domain events; the aggregate is reconstituted by replaying them.
/// <para>
/// The class knows nothing about storage: a domain project that derives from it references only
/// <c>Koto.Domain</c>. Persistence (for example <c>Koto.EventSourcing.Marten</c>) lives in infrastructure.
/// </para>
/// </summary>
/// <typeparam name="TId">The aggregate identifier type.</typeparam>
public abstract class EventSourcedAggregateRoot<TId> : Entity<TId>, IEventSourcedAggregate
    where TId : notnull
{
    private readonly List<IDomainEvent> _uncommittedEvents = [];

    /// <summary>Initializes a new aggregate with the given <paramref name="id"/>.</summary>
    protected EventSourcedAggregateRoot(TId id) : base(id) { }

    /// <summary>Parameterless constructor for reconstitution.</summary>
    protected EventSourcedAggregateRoot() { }

    /// <summary>
    /// How many events of this aggregate are already stored: 0 for a new aggregate, the length of the stream after
    /// <see cref="Reconstitute{TAgg}"/>, moved forward by <see cref="ClearUncommittedEvents"/> after each commit.
    /// The store appends with "expected version = <see cref="Version"/> + uncommitted events", so two commands that
    /// changed the same loaded version cannot both win (optimistic concurrency, ADR-030).
    /// </summary>
    public long Version { get; private set; }

    /// <summary>Events raised since the last <see cref="ClearUncommittedEvents"/> call.</summary>
    public IReadOnlyList<IDomainEvent> UncommittedEvents => _uncommittedEvents.AsReadOnly();

    /// <summary>
    /// Applies <paramref name="event"/> to the aggregate state and records it as uncommitted.
    /// </summary>
    protected void RaiseEvent(IDomainEvent @event)
    {
        Apply(@event);
        _uncommittedEvents.Add(@event);
    }

    /// <summary>Mutates aggregate state in response to an event.</summary>
    protected abstract void Apply(IDomainEvent @event);

    /// <summary>
    /// Clears uncommitted events after they have been persisted; <see cref="Version"/> moves forward by their count.
    /// </summary>
    public void ClearUncommittedEvents()
    {
        Version += _uncommittedEvents.Count;
        _uncommittedEvents.Clear();
    }

    /// <summary>
    /// Creates an instance of <typeparamref name="TAgg"/> by replaying
    /// <paramref name="events"/> through <see cref="Apply"/>.
    /// </summary>
    public static TAgg Reconstitute<TAgg>(IEnumerable<IDomainEvent> events)
        where TAgg : EventSourcedAggregateRoot<TId>
    {
        var aggregate = (TAgg)Activator.CreateInstance(typeof(TAgg), nonPublic: true)!;
        foreach (var @event in events)
        {
            aggregate.Apply(@event);
            aggregate.Version++;
        }

        return aggregate;
    }
}
