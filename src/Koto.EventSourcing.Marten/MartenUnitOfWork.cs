using Koto.Application;
using Koto.Domain;
using Marten;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// Scoped tracker of the aggregates staged into the current Marten session through
/// <c>IEventSourcedRepository.Append</c>: their uncommitted events are cleared after a successful
/// commit, and only then.
/// </summary>
public sealed class MartenAggregateTracker
{
    private readonly List<IEventSourcedAggregate> _staged = [];

    /// <summary>Registers an aggregate before the commit.</summary>
    public void Track(IEventSourcedAggregate aggregate) => _staged.Add(aggregate);

    /// <summary>Clears the uncommitted events of every tracked aggregate (after the commit).</summary>
    public void ClearAll()
    {
        foreach (var aggregate in _staged)
            aggregate.ClearUncommittedEvents();
        _staged.Clear();
    }

    /// <summary>Drops the tracking without clearing events (rollback: the events were not saved).</summary>
    public void Reset() => _staged.Clear();
}

/// <summary>
/// <see cref="IUnitOfWork"/> over a Marten <see cref="IDocumentSession"/>: the events of several
/// aggregates and documents (for example ledger operations with an idempotent operation id) commit in
/// one transaction.
/// <para>
/// Pattern: <c>repo.Append(a); repo.Append(b); session.Store(doc); await uow.CommitAsync(ct);</c>
/// — all or nothing. Works with <c>TransactionBehavior</c>.
/// </para>
/// </summary>
public sealed class MartenUnitOfWork(
    IDocumentSession session,
    MartenAggregateTracker tracker) : IUnitOfWork
{
    private bool _active;

    /// <inheritdoc/>
    public bool HasActiveTransaction => _active;

    /// <inheritdoc/>
    public Task BeginTransactionAsync(CancellationToken ct = default)
    {
        // A Marten session is transactional on SaveChanges; no explicit Begin is needed.
        _active = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        await session.SaveChangesAsync(ct).ConfigureAwait(false);
        tracker.ClearAll();
        _active = false;
    }

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken ct = default)
    {
        session.EjectAllPendingChanges();
        tracker.Reset();
        _active = false;
        return Task.CompletedTask;
    }
}
