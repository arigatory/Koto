namespace Koto.Application;

/// <summary>
/// Base record for integration events. <see cref="OccurredAt"/> is required: the producer gives the time it
/// has — <c>TimeProvider.GetUtcNow()</c> in a handler, the domain's <c>now</c> in a translator — so the base
/// never reads the clock. <see cref="EventId"/> is created on first read unless it was set (a translator
/// derives a deterministic one from its cause); both are <c>init</c>-settable so deserialization on the
/// consumer side preserves the producer's identity (idempotency depends on this).
/// </summary>
/// <remarks>Equality compares the data, <see cref="OccurredAt"/> and <see cref="CorrelationId"/>, not <see cref="EventId"/>.</remarks>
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

    /// <inheritdoc/>
    public string? CorrelationId { get; init; }

    /// <summary>Events are equal when they are of the same type and carry the same data; <see cref="EventId"/> is not compared.</summary>
    public virtual bool Equals(IntegrationEvent? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && EqualityContract == other.EqualityContract
            && OccurredAt == other.OccurredAt
            && string.Equals(CorrelationId, other.CorrelationId, StringComparison.Ordinal));

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(EqualityContract, OccurredAt, CorrelationId);

    /// <inheritdoc/>
    string? IIntegrationEvent.PartitionKey => PartitionKey;

    /// <summary>
    /// The key that keeps this aggregate's events in order (<see cref="IIntegrationEvent.PartitionKey"/>):
    /// <c>protected override string? PartitionKey => OrderId.ToString();</c>. Protected, so it stays out of the JSON body.
    /// </summary>
    protected virtual string? PartitionKey => null;
}
