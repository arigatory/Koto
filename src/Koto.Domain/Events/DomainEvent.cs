namespace Koto.Domain;

/// <summary>
/// Base record for domain events. An event is a fact in the words of the domain; the base adds only its
/// identity, <see cref="EventId"/>. It reads no clock: when the moment matters, the event declares it and the
/// operation passes the time it was given (<c>record OrderCancelled(OrderId Id, DateTimeOffset CancelledAt)</c>,
/// built from <c>now</c>).
/// </summary>
/// <remarks>
/// <see cref="EventId"/> is created on first read, not in the constructor: a model that raises thousands of
/// events pays for an identifier only when something (an outbox, a log) asks for it. It is <c>init</c>-settable,
/// so deserialization keeps the original identity and a translator can derive a deterministic one.
/// Equality ignores the identifier: two records of the same fact are equal.
/// </remarks>
public abstract record DomainEvent : IDomainEvent
{
    private object? _eventId;

    /// <inheritdoc/>
    public Guid EventId
    {
        get
        {
            if (_eventId is Guid assigned)
                return assigned;
            Interlocked.CompareExchange(ref _eventId, Guid.NewGuid(), null);
            return (Guid)_eventId;
        }
        init => _eventId = value;
    }

    /// <summary>Events are equal when they are of the same type and carry the same data; <see cref="EventId"/> is not compared.</summary>
    public virtual bool Equals(DomainEvent? other) =>
        ReferenceEquals(this, other) || (other is not null && EqualityContract == other.EqualityContract);

    /// <inheritdoc/>
    public override int GetHashCode() => EqualityContract.GetHashCode();
}
