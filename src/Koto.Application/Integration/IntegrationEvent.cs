namespace Koto.Application;

/// <summary>
/// Base record for integration events. <see cref="OccurredAt"/> is required: the producer gives the time it has —
/// the field of the domain event that carries the moment, or <c>TimeProvider.GetUtcNow()</c> in a handler — so the
/// base never reads the clock. <see cref="EventId"/> is created on first read unless it was set (a producer that has to
/// name the same event the same way derives it from the cause); both are <c>init</c>-settable so deserialization on the
/// consumer side preserves the producer's identity (idempotency depends on this).
/// </summary>
/// <remarks>
/// <para>Equality compares the data and <see cref="OccurredAt"/>, not <see cref="EventId"/>.</para>
/// <para>
/// The correlation id is not part of the contract: it is transport metadata and travels beside the body (the Kafka
/// header <c>correlation-id</c>, taken from <c>CorrelationContext</c> when the event is sent), so a consumer on any
/// stack finds it in one place and the body never carries a <c>null</c> for it.
/// </para>
/// </remarks>
public abstract record IntegrationEvent : IIntegrationEvent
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

    /// <inheritdoc/>
    public required DateTimeOffset OccurredAt { get; init; }

    /// <summary>Events are equal when they are of the same type and carry the same data; <see cref="EventId"/> is not compared.</summary>
    public virtual bool Equals(IntegrationEvent? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && EqualityContract == other.EqualityContract
            && OccurredAt == other.OccurredAt);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(EqualityContract, OccurredAt);

    /// <inheritdoc/>
    string? IIntegrationEvent.PartitionKey => PartitionKey;

    /// <summary>
    /// The key that keeps this aggregate's events in order (<see cref="IIntegrationEvent.PartitionKey"/>):
    /// <c>protected override string? PartitionKey => OrderId.ToString();</c>. Protected, so it stays out of the JSON body.
    /// </summary>
    protected virtual string? PartitionKey => null;
}
