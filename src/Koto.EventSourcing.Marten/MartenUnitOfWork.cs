using System.Diagnostics;
using Koto.Application;
using Koto.Domain;
using Marten;
using Npgsql;
using Wolverine.Marten;
using Wolverine.Runtime;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// The event-sourced aggregates of the current unit of work, staged through <c>IEventSourcedRepository.Append</c>. The
/// unit of work hands their new events to the domain event handlers, writes them into their streams at commit and
/// clears them after a successful commit, and only then. A staged aggregate is what the repository returns for its id
/// until the commit, so a domain event handler sees the change the command made.
/// <para>
/// It also guards the session: only the unit of work saves it while a command runs (the save is the commit of the
/// command's transaction), and a save of the session never loses the events of a staged aggregate.
/// </para>
/// </summary>
public sealed class MartenAggregateTracker
{
    private readonly List<Staged> _staged = [];
    // The transaction of the unit of work: whether one is open, whether LockAsync already ran in it, what it read.
    private readonly HashSet<(Type Type, Guid Stream)> _read = [];
    private bool _inTransaction;
    private bool _locked;
    private bool _guarding;
    private bool _queued;
    private bool _commandRuns;
    private bool _unitOfWorkSaves;

    internal void Track(IDocumentSession session, IEventSourcedAggregate aggregate, Type type, Guid stream, long version)
    {
        Guard(session);

        if (!_staged.Exists(s => ReferenceEquals(s.Aggregate, aggregate)))
            _staged.Add(new Staged(aggregate, type, stream, version));
    }

    // From here until the command's transaction ends, only the unit of work saves the session.
    internal void CommandStarts(IDocumentSession session)
    {
        Guard(session);
        _commandRuns = true;
    }

    internal void CommandEnds() => _commandRuns = false;

    // The unit of work saves the session itself: the commit, or the rollback through a refused commit.
    internal async Task SaveAsUnitOfWork(Func<Task> save)
    {
        _unitOfWorkSaves = true;
        try
        {
            await save().ConfigureAwait(false);
        }
        finally
        {
            _unitOfWorkSaves = false;
        }
    }

    // A save of the session past the unit of work throws instead of committing half a command or losing staged events.
    private void Guard(IDocumentSession session)
    {
        if (!_guarding)
        {
            session.Listeners.Add(new SaveGuard(this));
            _guarding = true;
        }

        if (!_queued)
        {
            // Marten skips a save without work, listeners and all: one statement makes the guard run.
            session.QueueSqlCommand("SELECT 1");
            _queued = true;
        }
    }

    internal IEventSourcedAggregate? Find(Type type, Guid stream) =>
        _staged.Find(s => s.Type == type && s.Stream == stream)?.Aggregate;

    internal void Began()
    {
        _inTransaction = true;
        _locked = false;
        _read.Clear();
    }

    internal void Read(Type type, Guid stream) => _read.Add((type, stream));

    // The three mistakes LockAsync refuses (B4); true when there is something to lock.
    internal bool Lock(Type type, IReadOnlyCollection<Guid> streams)
    {
        if (!_inTransaction)
        {
            throw new InvalidOperationException(
                $"LockAsync of {type.Name} runs outside the transaction of a command: a lock lasts until the transaction " +
                "ends, and without one it would end with the statement. Call it in the handler of a command " +
                "(AddTransactionBehavior opens its transaction).");
        }

        if (_locked)
        {
            throw new InvalidOperationException(
                $"LockAsync of {type.Name} is called a second time in this transaction. The order between two calls is " +
                "not the order of the ids, so two commands could still wait for each other in a circle: put every id into " +
                "one call at the start of the handler.");
        }

        foreach (var stream in streams)
        {
            if (_read.Contains((type, stream)) || Find(type, stream) is not null)
            {
                throw new InvalidOperationException(
                    $"{type.Name} {stream} was already read in this unit of work, before LockAsync: its version was read " +
                    "before the lock, so the lock would not protect it. Lock first, then read: await " +
                    "repository.LockAsync([first, second], ct) at the start of the handler, then GetByIdAsync.");
            }
        }

        if (streams.Count == 0)
            return false;
        _locked = true;
        return true;
    }

    // The events raised since the last call, for the domain event handlers.
    internal IReadOnlyList<IDomainEvent> TakeRaised()
    {
        var raised = new List<IDomainEvent>();
        // A handler may stage another aggregate while this runs: iterate over a copy.
        foreach (var staged in _staged.ToArray())
        {
            var events = staged.Aggregate.UncommittedEvents;
            for (; staged.Handed < events.Count; staged.Handed++)
                raised.Add(events[staged.Handed]);
        }

        return raised;
    }

    // Starts or appends to the stream of every staged aggregate, at the version it was loaded at.
    internal void WriteTo(IDocumentSession session)
    {
        foreach (var staged in _staged)
        {
            var events = staged.Aggregate.UncommittedEvents.Cast<object>().ToArray();
            if (events.Length == 0)
                continue;
            if (staged.Version == 0)
                session.Events.StartStream(staged.Type, staged.Stream, events);
            else
                session.Events.Append(staged.Stream, staged.Version + events.Length, events);
        }
    }

    /// <summary>Clears the uncommitted events of every staged aggregate (after the commit).</summary>
    internal void ClearAll()
    {
        foreach (var staged in _staged)
            staged.Aggregate.ClearUncommittedEvents();
        Reset();
    }

    /// <summary>Drops the staging without clearing events (rollback: the events were not saved).</summary>
    internal void Reset()
    {
        _inTransaction = false;
        _locked = false;
        _read.Clear();
        _staged.Clear();
        _queued = false;
    }

    private void RefuseASaveOfTheSession()
    {
        if (_unitOfWorkSaves)
            return;

        if (_commandRuns)
        {
            throw new InvalidOperationException(
                "Koto: IDocumentSession.SaveChangesAsync was called while a command runs. The session's save is the commit " +
                "of the command's transaction, so it would commit half the command. Leave the commit to the unit of work: " +
                "the command pipeline commits the session's documents, events and SQL when the handler returns.");
        }

        // The staged aggregates whose events only the commit of the unit of work writes.
        var unwritten = _staged.Where(s => s.Aggregate.UncommittedEvents.Count > 0).ToList();
        if (unwritten.Count == 0)
            return;

        var aggregates = string.Join(", ", unwritten.Select(s => s.Type.Name).Distinct());
        var events = string.Join(", ", unwritten.SelectMany(s => s.Aggregate.UncommittedEvents).Select(e => e.GetType().Name).Distinct());
        throw new InvalidOperationException(
            $"Koto: {aggregates} staged with IEventSourcedRepository.Append hold events ({events}) that only the unit of " +
            "work writes, and IDocumentSession.SaveChangesAsync would lose them. Commit through IUnitOfWork.CommitAsync() " +
            "(the command pipeline does it for you): it hands the events to their handlers and writes the streams and the " +
            "session's documents in one transaction.");
    }

    internal sealed class SaveGuard(MartenAggregateTracker tracker) : DocumentSessionListenerBase
    {
        public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            tracker.RefuseASaveOfTheSession();
            return Task.CompletedTask;
        }
    }

    private sealed class Staged(IEventSourcedAggregate aggregate, Type type, Guid stream, long version)
    {
        public IEventSourcedAggregate Aggregate { get; } = aggregate;
        public Type Type { get; } = type;
        public Guid Stream { get; } = stream;
        public long Version { get; } = version;
        public int Handed { get; set; }
    }
}

/// <summary>
/// <see cref="IUnitOfWork"/> over a Marten <see cref="IDocumentSession"/>: the only thing that commits in a Koto service
/// (ADR-042). The events of several aggregates and documents commit in one transaction.
/// <para>
/// Pattern: <c>repo.Append(a); repo.Append(b); session.Store(doc);</c> — the commit writes all of it or nothing. Works
/// with <c>TransactionBehavior</c>.
/// </para>
/// <para>
/// The unit of work is a database transaction (ADR-035): <see cref="BeginTransactionAsync"/> opens it on the session and
/// it is held while the handler runs, so the handler's reads and the SQL it runs on <c>session.Connection</c> belong
/// to the command. <see cref="CommitAsync"/> hands the new events of the staged aggregates to their domain event handlers
/// (<see cref="DomainEventDispatcher"/>, ADR-040; a handler may stage another aggregate, whose events are handled in the
/// next round), refreshes the read models the command asked for (<see cref="IReadModels"/>, ADR-045: an advisory lock
/// per key first, so a second command that refreshes the same key waits for this one to commit; a projection stores
/// its documents in the session), writes the streams, lets every <see cref="ICommitParticipant"/> write in the
/// transaction and commits;
/// <see cref="RollbackAsync"/> rolls it back and forgets the pending operations, the queued integration events and the
/// staged aggregates.
/// </para>
/// <para>
/// Integration events handed over by <c>IIntegrationEventPublisher</c> go into a Wolverine outbox over the same
/// session (<see cref="IMartenOutbox"/>, registered by <c>AddKotoMarten</c>): written in the commit's transaction, sent
/// after it, dropped by <see cref="RollbackAsync"/> (ADR-030). An event without a route (no Kafka topic, no consumer of
/// the service) is not dropped: the commit rolls back with an exception that names it. Each commit takes a fresh outbox, so the envelopes of a
/// commit that failed are never sent by a later commit of the scope. A stream changed by another command since it was
/// loaded makes <see cref="CommitAsync"/> throw <see cref="System.Data.DBConcurrencyException"/>.
/// </para>
/// </summary>
public sealed class MartenUnitOfWork : IUnitOfWork, IIntegrationEventOutbox
{
    private readonly IDocumentSession _session;
    private readonly MartenAggregateTracker _tracker;
    private readonly IWolverineRuntime? _wolverine;
    private readonly DomainEventDispatcher _domainEvents;
    private readonly ICommitParticipant[] _participants;
    private readonly List<IIntegrationEvent> _integrationEvents = [];
    private SessionParticipant? _sessionParticipant;
    private bool _active;

    /// <summary>Initializes the unit of work over the scope's session.</summary>
    /// <param name="session">The scope's Marten session.</param>
    /// <param name="tracker">The aggregates staged into the session.</param>
    /// <param name="outboxes">The Wolverine outbox over Marten when the service runs one; empty otherwise. Each commit
    /// with integration events writes them through a fresh outbox of the same Wolverine runtime.</param>
    /// <param name="domainEvents">Hands the raised domain events to their handlers.</param>
    /// <param name="participants">What else writes in the transaction before it commits.</param>
    public MartenUnitOfWork(
        IDocumentSession session,
        MartenAggregateTracker tracker,
        IEnumerable<IMartenOutbox> outboxes,
        DomainEventDispatcher domainEvents,
        IEnumerable<ICommitParticipant> participants)
    {
        ArgumentNullException.ThrowIfNull(outboxes);
        ArgumentNullException.ThrowIfNull(participants);
        _session = session;
        _tracker = tracker;
        _wolverine = (outboxes.FirstOrDefault() as MessageBus)?.Runtime;
        _domainEvents = domainEvents;
        _participants = [.. participants];
    }

    /// <inheritdoc/>
    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        // The session's reads and the SQL the handler runs on session.Connection go through this transaction.
        await _session.BeginTransactionAsync(ct).ConfigureAwait(false);
        _active = true;
        _tracker.Began();
        _tracker.CommandStarts(_session);
    }

    /// <inheritdoc/>
    public void Enqueue(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        _integrationEvents.Add(integrationEvent);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A commit that fails rolls the transaction back and forgets the attempt, as <see cref="RollbackAsync"/> does: a
    /// refusal or an exception of a domain event handler, handlers that never stop, an integration event without a
    /// route, a conflict. The SQL the attempt ran on <c>session.Connection</c> never commits with a later command of the
    /// scope, and the connection goes back to the pool.
    /// </remarks>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        // Inside a command only TransactionBehavior commits: a commit from the handler would commit half the command.
        CommandTransaction.EnsureTheCommandCommits();
        var listenersBefore = _session.Listeners.Count;
        var saving = false;
        try
        {
            await _domainEvents.DispatchAsync(_ => Task.FromResult(_tracker.TakeRaised()), LockReadModelsAsync, ct).ConfigureAwait(false);
            _tracker.WriteTo(_session);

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
                    await IntegrationEventRoutes.SendAsync(outbox, integrationEvent).ConfigureAwait(false);
                _integrationEvents.Clear();
            }

            RegisteredDocuments.Check(_session);

            // Marten commits only when there is work: the SQL the handler ran itself and the participants' writes too.
            if (_active || _participants.Length > 0)
                _session.QueueSqlCommand("SELECT 1");
            if (_participants.Length > 0)
                Participant();

            saving = true;
            await _tracker.SaveAsUnitOfWork(() => MartenConflicts.SaveAsync(() => _session.SaveChangesAsync(ct))).ConfigureAwait(false);
            Ended();
            _tracker.ClearAll();
        }
        catch
        {
            // A save that failed was rolled back by Marten. A failure before the save left the transaction open: end it
            // here, or the next commit of the scope would commit what this attempt wrote on session.Connection.
            RemoveListeners(listenersBefore);
            if (saving)
                Ended();
            await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            RemoveListeners(listenersBefore);
        }
    }

    // One round trip and one statement on the session's connection: an advisory lock per key of a read model, taken in
    // the given order and held until the transaction ends. One statement, so its two seconds are for all the keys
    // together, as LockAsync's are for all its streams; then the attempt loses the race (55P03).
    private async Task LockReadModelsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        // Outside the transaction of a command (a test that writes its data) a lock would end with its statement.
        if (!_active)
            return;

        var command = ((NpgsqlConnection)_session.Connection!).CreateCommand();
        await using var _ = command.ConfigureAwait(false);
        command.CommandText = StreamLock.ReadModels;
        command.Parameters.AddWithValue("names", names.ToArray());
        var started = Stopwatch.GetTimestamp();
        try
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (StreamLock.RanOut(e, Stopwatch.GetElapsedTime(started)))
        {
            throw new ReadModelLockTimeout(e);
        }
    }

    // The outbox of the commit listens to the session for this commit only; the guard of the staged aggregates stays.
    private void RemoveListeners(int keep)
    {
        for (var i = _session.Listeners.Count - 1; i >= keep; i--)
        {
            if (_session.Listeners[i] is not MartenAggregateTracker.SaveGuard)
                _session.Listeners.RemoveAt(i);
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

        Ended();
        // Marten has no public rollback for a session's transaction: a save whose participant refuses to commit makes
        // Marten roll it back, close the connection and leave the session ready for the next transaction.
        var participant = Participant();
        participant.RollingBack = true;
        _session.QueueSqlCommand("SELECT 1");
        try
        {
            await _tracker.SaveAsUnitOfWork(() => _session.SaveChangesAsync(CancellationToken.None)).ConfigureAwait(false);
        }
        catch (Exception exception) when (SessionParticipant.Ended(exception))
        {
        }
        finally
        {
            participant.RollingBack = false;
            _session.EjectAllPendingChanges();
        }
    }

    // The command's transaction is over: the session saves on its own again.
    private void Ended()
    {
        _active = false;
        _tracker.CommandEnds();
    }

    // One participant of the session's transaction for the life of the unit of work.
    private SessionParticipant Participant()
    {
        if (_sessionParticipant is null)
        {
            _sessionParticipant = new SessionParticipant(_participants);
            ((ITransactionParticipantRegistrar)_session).AddTransactionParticipant(_sessionParticipant);
        }

        return _sessionParticipant;
    }

    /// <summary>
    /// Takes part in the session's transaction right before it commits: lets the Koto participants write in it, or
    /// refuses the commit when the unit of work rolls back, so that Marten rolls the transaction back.
    /// </summary>
    private sealed class SessionParticipant(ICommitParticipant[] participants) : ITransactionParticipant
    {
        public bool RollingBack { get; set; }

        public async Task BeforeCommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
        {
            if (RollingBack)
                throw new RollbackRequestedException();
            foreach (var participant in participants)
                await participant.BeforeCommitAsync(transaction, token).ConfigureAwait(false);
        }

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
