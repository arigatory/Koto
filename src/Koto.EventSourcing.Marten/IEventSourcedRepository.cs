using Koto.Domain;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// Persistence contract for event-sourced aggregate roots.
/// Unlike EF Core repositories, <see cref="SaveAsync"/> is explicit because Marten
/// does not use a shared Unit of Work / DbContext transaction.
/// </summary>
public interface IEventSourcedRepository<TAgg, TId>
    where TAgg : EventSourcedAggregateRoot<TId>
    where TId : notnull
{
    /// <summary>
    /// Reconstitutes <typeparamref name="TAgg"/> from its event stream,
    /// or returns <c>null</c> if the stream does not exist.
    /// </summary>
    Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default);

    /// <summary>
    /// Appends uncommitted events to the aggregate's stream and saves them atomically
    /// (single-aggregate convenience: <see cref="Append"/> + commit).
    /// </summary>
    Task SaveAsync(TAgg aggregate, CancellationToken ct = default);

    /// <summary>
    /// Stages uncommitted events into the current session WITHOUT saving. Combine multiple
    /// aggregates and documents in one transaction, then commit via <c>IUnitOfWork.CommitAsync</c>
    /// (see <see cref="MartenUnitOfWork"/>). Events are cleared only after the commit succeeds.
    /// </summary>
    void Append(TAgg aggregate);
}
