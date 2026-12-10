using Koto.Application;
using Koto.Domain;
using Marten;
using Npgsql;
using Wolverine.Marten;
using Wolverine.Runtime;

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
/// The unit of work is a database transaction (ADR-035): <see cref="BeginTransactionAsync"/> opens it on the session and
/// it is held while the handler runs, so the handler's reads and the SQL it runs on <c>session.Connection</c> belong
/// to the command. <see cref="CommitAsync"/> commits it; <see cref="RollbackAsync"/> rolls it back and forgets the
/// pending operations, the queued integration events and the tracked aggregates.
/// </para>
/// <para>
/// Integration events handed over by <c>IIntegrationEventPublisher</c> go into a Wolverine outbox over the same
/// session (<see cref="IMartenOutbox"/>, registered by <c>AddKotoMarten</c>): written in the commit's transaction, sent
/// after it, dropped by <see cref="RollbackAsync"/> (ADR-030). Each commit takes a fresh outbox, so the envelopes of a
/// commit that failed are never sent by a later commit of the scope. A stream changed by another command since it was
/// loaded makes <see cref="CommitAsync"/> throw <see cref="System.Data.DBConcurrencyException"/>.
/// </para>
/// </summary>
public sealed class MartenUnitOfWork : IUnitOfWork, IIntegrationEventOutbox
{
    private readonly IDocumentSession _session;
    private readonly MartenAggregateTracker _tracker;
    private readonly IWolverineRuntime? _wolverine;
    private readonly List<IIntegrationEvent> _integrationEvents = [];
    private RollbackParticipant? _rollback;
    private bool _active;

    /// <summary>Initializes the unit of work over the scope's session.</summary>
    /// <param name="session">The scope's Marten session.</param>
    /// <param name="tracker">The aggregates staged into the session.</param>
    /// <param name="outboxes">The Wolverine outbox over Marten when the service runs one; empty otherwise. Each commit
    /// with integration events writes them through a fresh outbox of the same Wolverine runtime.</param>
    public MartenUnitOfWork(IDocumentSession session, MartenAggregateTracker tracker, IEnumerable<IMartenOutbox> outboxes)
    {
        ArgumentNullException.ThrowIfNull(outboxes);
        _session = session;
        _tracker = tracker;
        _wolverine = (outboxes.FirstOrDefault() as MessageBus)?.Runtime;
    }

    /// <inheritdoc/>
    public bool HasActiveTransaction => _active;

    /// <inheritdoc/>
    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        // The session's reads and the SQL the handler runs on session.Connection go through this transaction.
        await _session.BeginTransactionAsync(ct).ConfigureAwait(false);
        _active = true;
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
        var listenersBefore = _session.Listeners.Count;
        try
        {
            if (_integrationEvents.Count > 0)
            {
                var runtime = _wolverine ?? throw new InvalidOperationException(
                    $"{_integrationEvents.Count} integration event(s) " +
                    $"({string.Join(", ", _integrationEvents.Select(e => e.GetType().Name).Distinct())}) are waiting for this " +
                    "commit, but the service has no Wolverine outbox over Marten, so they would be lost. Register Marten with " +
                    "AddKotoMarten (it calls IntegrateWithWolverine) and run Wolverine.");

                // A fresh outbox for this commit: it writes the envelopes in the session's transaction and sends them
                // after SaveChanges. Its listener leaves the session with the commit, whatever the outcome.
                var outbox = new MartenOutbox(runtime, _session);
                foreach (var integrationEvent in _integrationEvents)
                    await outbox.PublishAsync(integrationEvent).ConfigureAwait(false);
                _integrationEvents.Clear();
            }

            // Marten commits only when there is work: the SQL the handler ran itself is work too.
            if (_active)
                _session.QueueSqlCommand("SELECT 1");

            await MartenConflicts.SaveAsync(() => _session.SaveChangesAsync(ct)).ConfigureAwait(false);
            _tracker.ClearAll();
        }
        finally
        {
            // Marten ends the transaction itself: committed, or rolled back when the save failed.
            _active = false;
            while (_session.Listeners.Count > listenersBefore)
                _session.Listeners.RemoveAt(_session.Listeners.Count - 1);
        }
    }

    /// <inheritdoc/>
    public async Task RollbackAsync(CancellationToken ct = default)
    {
        _session.EjectAllPendingChanges();
        _integrationEvents.Clear();
        _tracker.Reset();
        if (!_active)
            return;

        _active = false;
        // Marten has no public rollback for a session's transaction: a save whose only participant refuses to commit
        // makes Marten roll it back, close the connection and leave the session ready for the next transaction.
        if (_rollback is null)
        {
            _rollback = new RollbackParticipant();
            ((ITransactionParticipantRegistrar)_session).AddTransactionParticipant(_rollback);
        }

        _rollback.Armed = true;
        _session.QueueSqlCommand("SELECT 1");
        try
        {
            await _session.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (RollbackParticipant.Ended(exception))
        {
        }
        finally
        {
            _rollback.Armed = false;
            _session.EjectAllPendingChanges();
        }
    }

    /// <summary>Refuses the commit it is armed for, so that Marten rolls the transaction back.</summary>
    private sealed class RollbackParticipant : ITransactionParticipant
    {
        public bool Armed { get; set; }

        public Task BeforeCommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
            Armed ? Task.FromException(new RollbackRequestedException()) : Task.CompletedTask;

        // Rolled back as asked, or the transaction had already failed in the database and Marten rolled it back.
        public static bool Ended(Exception? exception)
        {
            for (; exception is not null; exception = exception.InnerException)
            {
                if (exception is RollbackRequestedException or NpgsqlException)
                    return true;
            }

            return false;
        }
    }

    private sealed class RollbackRequestedException() : Exception("Koto: the unit of work rolls the transaction back.");
}
