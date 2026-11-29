using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// The port through which a handler loads and stores an event-sourced aggregate — the counterpart of
/// <see cref="IRepository{TAgg,TId}"/> (ADR-005). It belongs to the application layer; the implementation lives
/// in infrastructure (Koto.EventSourcing.Marten), so a handler never makes the application reference the store.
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
    /// Events are cleared only after the commit succeeds.
    /// </summary>
    void Append(TAgg aggregate);
}
