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

    /// <summary>
    /// Locks the streams of the aggregates with these <paramref name="ids"/> until the command commits or rolls back,
    /// taking them in the order of their ids — see <see cref="IRepository{TAgg,TId}.LockAsync"/>. Call it once, at the
    /// start of the handler, before reading any of them:
    /// <code>
    /// await tills.LockAsync([command.From, command.To], ct);
    /// </code>
    /// The lock waits at most two seconds in all, however many commands hold the streams in turn; then the attempt
    /// loses the race and <c>TransactionBehavior</c> repeats the command. An id with no stream locks nothing.
    /// </summary>
    /// <param name="ids">The aggregates to lock; their order does not matter, duplicates are ignored.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="InvalidOperationException">Called outside the transaction of a command; called a second time
    /// in the same transaction (put every id into one call); or over an aggregate this unit of work has already read,
    /// whose version was read before the lock, so the lock would not protect it.</exception>
    /// <exception cref="NotSupportedException">The repository cannot lock: a hand-written one.</exception>
    Task LockAsync(IEnumerable<TId> ids, CancellationToken ct = default) =>
        throw new NotSupportedException(LockingRepositories.NotImplemented(GetType()));
}
