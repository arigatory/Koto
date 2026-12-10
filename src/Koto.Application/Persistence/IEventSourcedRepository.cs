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
    /// Stages the aggregate in the current unit of work. Its commit (<see cref="IUnitOfWork.CommitAsync"/>, which the
    /// command pipeline runs) hands the new events to their domain event handlers and writes them into the stream,
    /// together with everything else the command changed. Events are cleared only after the commit succeeds.
    /// </summary>
    void Append(TAgg aggregate);
}
