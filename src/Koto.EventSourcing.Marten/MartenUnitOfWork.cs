using Koto.Application;
using Koto.Domain;
using Marten;
using Wolverine.Marten;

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
/// <para>
/// Integration events handed over by <c>IIntegrationEventPublisher</c> go into the Wolverine outbox over the same
/// session (<see cref="IMartenOutbox"/>, registered by <c>AddKotoMarten</c>): written in the commit's transaction, sent
/// after it, dropped by <see cref="RollbackAsync"/> (ADR-030). A stream changed by another command since it was loaded
/// makes <see cref="CommitAsync"/> throw <see cref="System.Data.DBConcurrencyException"/>.
/// </para>
/// </summary>
public sealed class MartenUnitOfWork : IUnitOfWork, IIntegrationEventOutbox
{
    private readonly IDocumentSession _session;
    private readonly MartenAggregateTracker _tracker;
    private readonly IMartenOutbox? _outbox;
    private readonly List<IIntegrationEvent> _integrationEvents = [];
    private bool _active;

    /// <summary>Initializes the unit of work over the scope's session.</summary>
    /// <param name="session">The scope's Marten session.</param>
    /// <param name="tracker">The aggregates staged into the session.</param>
    /// <param name="outboxes">The Wolverine outbox over Marten when the service runs one; empty otherwise.</param>
    public MartenUnitOfWork(IDocumentSession session, MartenAggregateTracker tracker, IEnumerable<IMartenOutbox> outboxes)
    {
        ArgumentNullException.ThrowIfNull(outboxes);
        _session = session;
        _tracker = tracker;
        _outbox = outboxes.FirstOrDefault();
    }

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
    public void Enqueue(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        _integrationEvents.Add(integrationEvent);
    }

    /// <inheritdoc/>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (_integrationEvents.Count > 0)
        {
            var outbox = _outbox ?? throw new InvalidOperationException(
                $"{_integrationEvents.Count} integration event(s) " +
                $"({string.Join(", ", _integrationEvents.Select(e => e.GetType().Name).Distinct())}) are waiting for this " +
                "commit, but the service has no Wolverine outbox over Marten, so they would be lost. Register Marten with " +
                "AddKotoMarten (it calls IntegrateWithWolverine) and run Wolverine.");

            // The outbox writes the envelopes in the session's transaction and sends them after SaveChanges.
            outbox.Enroll(_session);
            foreach (var integrationEvent in _integrationEvents)
                await outbox.PublishAsync(integrationEvent).ConfigureAwait(false);
            _integrationEvents.Clear();
        }

        await MartenConflicts.SaveAsync(() => _session.SaveChangesAsync(ct)).ConfigureAwait(false);
        _tracker.ClearAll();
        _active = false;
    }

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken ct = default)
    {
        _session.EjectAllPendingChanges();
        _integrationEvents.Clear();
        _tracker.Reset();
        _active = false;
        return Task.CompletedTask;
    }
}
