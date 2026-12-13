using Koto.Application;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Koto.Testing.Fakes;

/// <summary>
/// Aggregates kept in memory, shared by every <see cref="InMemoryUnitOfWork"/> created over it — the "database" of a
/// prototype, a console or a test. Register it once (singleton): <c>services.AddKotoInMemoryPersistence()</c>.
/// It keeps a committed copy of each aggregate and its version; nobody outside the store holds that copy. The
/// integration events the commits sent are in <see cref="Published"/>.
/// </summary>
public sealed class InMemoryStore
{
    private readonly Dictionary<(Type Type, object Id), Row> _rows = [];
    private readonly Dictionary<(Type Model, object Key), object> _readModels = [];
    private readonly List<IIntegrationEvent> _published = [];

    private readonly Dictionary<(Type Type, object Id), SemaphoreSlim> _locks = [];

    internal object Gate { get; } = new();

    // How long a lock waits in all for other units of work to let go, as LockAsync on the database (two seconds).
    internal static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    // The lock of a row: taken by LockAsync until the end of the transaction, and by a commit that writes the row.
    internal SemaphoreSlim LockOf((Type Type, object Id) key)
    {
        lock (Gate)
        {
            if (!_locks.TryGetValue(key, out var gate))
                _locks[key] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }

    // Call under Gate.
    internal Dictionary<(Type Type, object Id), Row> Rows => _rows;

    /// <summary>
    /// The integration events that left with a commit, in order — what a broker would have received. An event of a
    /// command that was refused, rolled back or repeated after a conflict is not here, as an outbox drops it.
    /// </summary>
    public IReadOnlyList<IIntegrationEvent> Published
    {
        get
        {
            lock (Gate)
                return [.. _published];
        }
    }

    // Call under Gate.
    internal List<IIntegrationEvent> Sent => _published;

    // The committed rows of the read models (InMemoryReadModel): a copy nobody else holds. Call under Gate.
    internal Dictionary<(Type Model, object Key), object> ReadModels => _readModels;

    internal object? ReadModel((Type Model, object Key) key)
    {
        lock (Gate)
            return _readModels.GetValueOrDefault(key);
    }

    internal IReadOnlyList<KeyValuePair<(Type Model, object Key), object>> ReadModelsOf(Type model)
    {
        lock (Gate)
            return [.. _readModels.Where(row => row.Key.Model == model)];
    }

    internal Row? Read((Type Type, object Id) key)
    {
        lock (Gate)
            return _rows.GetValueOrDefault(key);
    }

    internal IReadOnlyList<KeyValuePair<(Type Type, object Id), Row>> ReadAll(Type type)
    {
        lock (Gate)
            return [.. _rows.Where(row => row.Key.Type == type)];
    }

    /// <summary>A committed aggregate: a copy nobody else holds, and how many commits have changed it.</summary>
    internal sealed record Row(object Committed, long Version);
}

/// <summary>
/// An <see cref="IUnitOfWork"/> over an <see cref="InMemoryStore"/> that behaves like one over a database:
/// <list type="bullet">
/// <item><description>it reads its own copy of an aggregate (the same instance for the whole unit of work), so a
/// change is seen by nobody else before <see cref="CommitAsync"/>;</description></item>
/// <item><description>a commit hands the domain events of every aggregate the unit of work touched to their handlers
/// first (<see cref="DomainEventDispatcher"/>, ADR-040: a handler reads the same copies and may change other aggregates),
/// then writes every added, changed or deleted aggregate at once (<see cref="CommittedEvents"/> lists the events);</description></item>
/// <item><description>a commit over an aggregate another unit of work committed first since it was read throws
/// <see cref="System.Data.DBConcurrencyException"/> — the same exception as EF Core's and Marten's units of work, so
/// <c>TransactionBehavior</c> repeats the command — and writes nothing;</description></item>
/// <item><description>a commit that adds an aggregate under a stored id throws a
/// <see cref="System.Data.Common.DbException"/> with <c>SqlState</c> 23505, as PostgreSQL does:
/// <c>TransactionBehavior</c> repeats the command, and after the last attempt answers
/// <c>general.aggregate.already-exists</c>;</description></item>
/// <item><description>it is the transactional outbox of its integration events (<see cref="IIntegrationEventPublisher"/>,
/// <see cref="IIntegrationEventOutbox"/>): an event published in the unit of work leaves with its commit, into
/// <see cref="InMemoryStore.Published"/>, and a rollback drops it;</description></item>
/// <item><description>a rollback discards the changes, the copies and the events: the next read starts over. A failed
/// commit (a conflict, a refusal of a domain event handler) does the same.</description></item>
/// <item><description>it refreshes the read models the command asked for (<see cref="IReadModels"/>, ADR-045) inside
/// the commit, after the domain event handlers; what a projection writes through an
/// <see cref="InMemoryReadModel{TKey,TModel}"/> lands with the commit and is dropped by a rollback, and a second unit
/// of work that refreshes the same key waits for the first to commit, as on PostgreSQL.</description></item>
/// <item><description>it locks as a database does (<see cref="InMemoryRepository{TAgg,TId}.LockAsync"/>): a lock is held
/// until the commit or the rollback, another lock waits at most two seconds in all and then loses
/// the race (<see cref="System.Data.DBConcurrencyException"/>), and a commit that changes a locked aggregate waits for
/// the lock as an <c>UPDATE</c> waits for a locked row. Disposing the unit of work (the end of the scope) releases its
/// locks.</description></item>
/// </list>
/// With <c>AddTransactionBehavior()</c> every command commits or rolls back by itself. An aggregate is copied field
/// by field (it needs no constructor, setters or serializer contract); a change is what makes the copy differ from
/// what was read, as a database writes only the rows that changed.
/// </summary>
public sealed class InMemoryUnitOfWork : IUnitOfWork, IIntegrationEventOutbox, IIntegrationEventPublisher, IDisposable
{
    // The locks this unit of work holds until its transaction ends.
    private readonly HashSet<(Type Type, object Id)> _held = [];
    private bool _inTransaction;
    private bool _locked;
    // What this unit of work has read or added, by key: its own instance, and what it was when read.
    private readonly Dictionary<(Type Type, object Id), Tracked> _tracked = [];
    // The rows of read models this unit of work wrote and has not committed; null: removed.
    private readonly Dictionary<(Type Model, object Key), object?> _readModels = [];
    private readonly DomainEventDispatcher? _domainEvents;
    private readonly List<IIntegrationEvent> _outbox = [];
    private IReadOnlyList<IDomainEvent> _committedEvents = [];

    /// <summary>A unit of work over a store of its own — for a test that needs nothing else; no domain event handlers run.</summary>
    public InMemoryUnitOfWork() : this(new InMemoryStore()) { }

    /// <summary>A unit of work over a shared <paramref name="store"/>.</summary>
    /// <param name="store">The store to read and write.</param>
    /// <param name="domainEvents">Runs the domain event handlers at commit; <c>AddKotoInMemoryPersistence</c> passes the scope's.
    /// Without it the events are only listed in <see cref="CommittedEvents"/>.</param>
    public InMemoryUnitOfWork(InMemoryStore store, DomainEventDispatcher? domainEvents = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
        _domainEvents = domainEvents;
    }

    /// <summary>The store this unit of work writes to.</summary>
    public InMemoryStore Store { get; }

    /// <summary>The domain events released by the last commit, in the order they were raised.</summary>
    public IReadOnlyList<IDomainEvent> CommittedEvents => _committedEvents;

    /// <inheritdoc/>
    public Task BeginTransactionAsync(CancellationToken ct = default)
    {
        _inTransaction = true;
        _locked = false;
        return Task.CompletedTask;
    }

    /// <summary>Releases the locks the unit of work still holds.</summary>
    public void Dispose() => EndTransaction();

    private void EndTransaction()
    {
        _inTransaction = false;
        _locked = false;
        foreach (var key in _held)
            Store.LockOf(key).Release();
        _held.Clear();
    }

    // The three mistakes LockAsync refuses (B4), then the locks in a stable order, so two units of work never wait for
    // each other in a circle.
    internal async Task LockAsync(Type type, IEnumerable<object> ids, CancellationToken ct)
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

        var keys = ids.Distinct().Select(id => (Type: type, Id: id)).ToList();
        foreach (var key in keys)
        {
            if (_tracked.ContainsKey(key))
            {
                throw new InvalidOperationException(
                    $"{type.Name} {key.Id} was already read in this unit of work, before LockAsync: its version was read " +
                    "before the lock, so the lock would not protect it. Lock first, then read: await " +
                    "repository.LockAsync([first, second], ct) at the start of the handler, then GetByIdAsync.");
            }
        }

        if (keys.Count == 0)
            return;
        _locked = true;
        await AcquireAsync(keys, ct).ConfigureAwait(false);
    }

    // Two seconds in all, as the lock of the database: not two for each aggregate.
    private async Task AcquireAsync(IEnumerable<(Type Type, object Id)> keys, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var key in keys.Where(key => !_held.Contains(key)).OrderBy(Order, StringComparer.Ordinal))
        {
            var left = InMemoryStore.LockTimeout - System.Diagnostics.Stopwatch.GetElapsedTime(started);
            if (!await Store.LockOf(key).WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, ct).ConfigureAwait(false))
            {
                throw new System.Data.DBConcurrencyException(
                    $"{key.Type.Name} {key.Id}: waited {InMemoryStore.LockTimeout.TotalSeconds} s in all for the locks " +
                    "other units of work hold (lock timeout).");
            }

            _held.Add(key);
        }
    }

    private static string Order((Type Type, object Id) key) => $"{key.Type.FullName}\u0000{key.Id}";

    /// <inheritdoc/>
    /// <exception cref="System.Data.DBConcurrencyException">
    /// Another unit of work committed one of the changed aggregates after this one read it; nothing is written.
    /// </exception>
    /// <exception cref="System.Data.Common.DbException">
    /// An added aggregate's id is already stored (<c>SqlState</c> 23505, as PostgreSQL); nothing is written.
    /// </exception>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        // As on EF Core and Marten: inside a command only TransactionBehavior commits.
        CommandTransaction.EnsureTheCommandCommits();
        // And a Wolverine handler does not commit: the command it sends does (ADR-042).
        WolverineHandlerFlow.EnsureACommandWrites(typeof(InMemoryUnitOfWork));
        try
        {
            await CommitOnceAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // A failed commit is a rollback, as in a database: a later commit writes nothing of this attempt.
            await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        EndTransaction();
    }

    private async Task CommitOnceAsync(CancellationToken ct)
    {
        var events = new List<IDomainEvent>();
        if (_domainEvents is not null)
        {
            await _domainEvents.DispatchAsync(
                _ => Task.FromResult<IReadOnlyList<IDomainEvent>>(TakeRaised(events)), LockReadModelsAsync, ct).ConfigureAwait(false);
        }
        else
        {
            TakeRaised(events);
        }

        // An aggregate that was read and is written now waits for the lock another unit of work holds on it, as an
        // UPDATE waits for a locked row; the lock is held until the end of the commit.
        var writes = _tracked.Where(entry => entry.Value.IsWritten).ToList();
        await AcquireAsync(writes.Where(entry => entry.Value.Version is not null).Select(entry => entry.Key), ct).ConfigureAwait(false);
        lock (Store.Gate)
        {
            foreach (var (key, tracked) in writes)
            {
                var row = Store.Rows.GetValueOrDefault(key);
                if (tracked.Version is null && row is not null)
                    throw new DuplicateKey($"{key.Type.Name} {key.Id} is already stored: an aggregate is added once.");
                if (tracked.Version is { } version && row?.Version != version)
                    throw Conflict(key);
            }

            foreach (var (key, tracked) in writes)
            {
                if (tracked.Deleted)
                {
                    Store.Rows.Remove(key);
                    _tracked.Remove(key);
                    continue;
                }

                var row = new InMemoryStore.Row(ObjectGraph.Copy(tracked.Aggregate), (tracked.Version ?? 0) + 1);
                Store.Rows[key] = row;
                _tracked[key] = new Tracked(tracked.Aggregate, row);
            }

            foreach (var (key, model) in _readModels)
            {
                if (model is null)
                    Store.ReadModels.Remove(key);
                else
                    Store.ReadModels[key] = ObjectGraph.Copy(model);
            }

            _readModels.Clear();
            _committedEvents = events;
            Store.Sent.AddRange(_outbox);
            _outbox.Clear();
        }
    }

    // The keys of the read models the commit refreshes, locked like rows: until the transaction ends, two seconds in
    // all, then the attempt loses the race. The rows the command changed come first, as on the database, where its
    // writes have locked them before the commit asks for the keys: two commands never wait for each other in a circle
    // that the database would not have.
    private async Task LockReadModelsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        await AcquireAsync(_tracked.Where(entry => entry.Value is { IsWritten: true, Version: not null }).Select(entry => entry.Key), ct).ConfigureAwait(false);
        await AcquireAsync(names.Select(name => (Type: typeof(ReadModelKey), Id: (object)name)), ct).ConfigureAwait(false);
    }

    private sealed class ReadModelKey;

    internal object? FindReadModel(Type model, object key)
    {
        if (_readModels.TryGetValue((model, key), out var own))
            return own;
        return Store.ReadModel((model, key)) is { } committed ? ObjectGraph.Copy(committed) : null;
    }

    // This unit of work's own rows of the model, then the committed ones it has not written.
    internal List<object> ReadModelsOf(Type model)
    {
        List<object> found = [.. _readModels.Where(row => row.Key.Model == model && row.Value is not null).Select(row => row.Value!)];
        foreach (var (key, committed) in Store.ReadModelsOf(model))
        {
            if (!_readModels.ContainsKey(key))
                found.Add(ObjectGraph.Copy(committed));
        }

        return found;
    }

    internal void SaveReadModel(Type model, object key, object? row) => _readModels[(model, key)] = row;

    /// <summary>Holds <paramref name="integrationEvent"/> until the next commit; a rollback drops it.</summary>
    public void Enqueue(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        _outbox.Add(integrationEvent);
    }

    /// <summary>Holds <paramref name="integrationEvent"/> until the next commit, like <see cref="Enqueue"/>.</summary>
    public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken ct = default)
    {
        Enqueue(integrationEvent);
        return Task.CompletedTask;
    }

    // The events raised since the last call, taken off the aggregates; all of them are also added to released.
    private List<IDomainEvent> TakeRaised(List<IDomainEvent> released)
    {
        var raised = new List<IDomainEvent>();
        // Clearing an empty list still counts as a change of it: leave the aggregates without events alone.
        foreach (var tracked in _tracked.Values.Where(tracked => tracked.Aggregate.DomainEvents.Count > 0).ToList())
        {
            raised.AddRange(tracked.Aggregate.DomainEvents);
            tracked.Aggregate.ClearDomainEvents();
        }

        released.AddRange(raised);
        return raised;
    }

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken ct = default)
    {
        foreach (var tracked in _tracked.Values)
            tracked.Aggregate.ClearDomainEvents();
        _tracked.Clear();
        _readModels.Clear();
        _outbox.Clear();
        _committedEvents = [];
        EndTransaction();
        return Task.CompletedTask;
    }

    // What a database says when a key is taken: TransactionBehavior reads the state and repeats the command.
    private sealed class DuplicateKey(string message) : System.Data.Common.DbException(message)
    {
        public override string SqlState => "23505";
    }

    private static System.Data.DBConcurrencyException Conflict((Type Type, object Id) key) =>
        new($"{key.Type.Name} {key.Id} was changed by another unit of work after this one read it.");

    internal void Add(Type type, object id, IHasDomainEvents aggregate)
    {
        _tracked[(type, id)] = _tracked.TryGetValue((type, id), out var known) && known.Version is not null
            ? known with { Aggregate = aggregate, Deleted = false }
            : new Tracked(aggregate, Read: null);
    }

    internal void Delete(Type type, object id, IHasDomainEvents aggregate)
    {
        if (_tracked.TryGetValue((type, id), out var known))
        {
            if (known.Version is null) _tracked.Remove((type, id));
            else _tracked[(type, id)] = known with { Deleted = true };
            return;
        }

        if (Store.Read((type, id)) is { } row)
            _tracked[(type, id)] = new Tracked(aggregate, row) { Deleted = true };
    }

    internal object? Find(Type type, object id)
    {
        if (_tracked.TryGetValue((type, id), out var known))
            return known.Deleted ? null : known.Aggregate;
        return Store.Read((type, id)) is { } row ? Load((type, id), row) : null;
    }

    // The unit of work's own aggregates of the type that match, then the committed ones it has not read that match:
    // the predicate reads the committed copy, and only a match is copied in, as a database returns only the rows found.
    internal List<object> Where(Type type, Func<object, bool> predicate)
    {
        List<object> found = [.. _tracked.Where(entry => entry.Key.Type == type && !entry.Value.Deleted && predicate(entry.Value.Aggregate))
            .Select(entry => (object)entry.Value.Aggregate)];
        foreach (var (key, row) in Store.ReadAll(type))
        {
            if (!_tracked.ContainsKey(key) && predicate(row.Committed))
                found.Add(Load(key, row));
        }

        return found;
    }

    private IHasDomainEvents Load((Type Type, object Id) key, InMemoryStore.Row row)
    {
        var aggregate = (IHasDomainEvents)ObjectGraph.Copy(row.Committed);
        _tracked[key] = new Tracked(aggregate, row);
        return aggregate;
    }

    // An aggregate of this unit of work and the committed row it was read from (null: added here).
    private sealed record Tracked(IHasDomainEvents Aggregate, InMemoryStore.Row? Read)
    {
        public bool Deleted { get; init; }

        public long? Version => Read?.Version;

        // Added, deleted, or different from what was read.
        public bool IsWritten => Read is null || Deleted || !ObjectGraph.Same(Aggregate, Read.Committed);
    }
}

/// <summary>
/// An <see cref="IRepository{TAgg,TId}"/> kept in an <see cref="InMemoryUnitOfWork"/>. Derive from it to stand in for a
/// repository interface of your own; extra queries use <see cref="Where"/>:
/// <code>
/// sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository&lt;Order, OrderId&gt;(unitOfWork), IOrderRepository
/// {
///     public Task&lt;bool&gt; HasOpenOrdersAsync(CustomerId customer, CancellationToken ct) =&gt;
///         Task.FromResult(Where(order =&gt; order.CustomerId == customer &amp;&amp; !order.IsCancelled).Any());
/// }
/// </code>
/// </summary>
public class InMemoryRepository<TAgg, TId> : IRepository<TAgg, TId>
    where TAgg : AggregateRoot<TId>
    where TId : notnull
{
    private readonly InMemoryUnitOfWork _unitOfWork;

    /// <summary>A repository that reads and writes through <paramref name="unitOfWork"/>.</summary>
    public InMemoryRepository(InMemoryUnitOfWork unitOfWork)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        _unitOfWork = unitOfWork;
    }

    /// <summary>
    /// The aggregates this unit of work sees — the committed ones and its own uncommitted changes — that match
    /// <paramref name="predicate"/>. Only a match is copied into the unit of work, so the predicate must only read.
    /// </summary>
    protected IEnumerable<TAgg> Where(Func<TAgg, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return _unitOfWork.Where(typeof(TAgg), aggregate => predicate((TAgg)aggregate)).Cast<TAgg>();
    }

    /// <inheritdoc/>
    public Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default) =>
        Task.FromResult((TAgg?)_unitOfWork.Find(typeof(TAgg), id));

    /// <inheritdoc/>
    public void Add(TAgg aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        _unitOfWork.Add(typeof(TAgg), aggregate.Id, aggregate);
    }

    /// <inheritdoc/>
    public void Delete(TAgg aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        _unitOfWork.Delete(typeof(TAgg), aggregate.Id, aggregate);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Locks for real, as the database does: until the commit or the rollback of the unit of work, in a stable order;
    /// another lock waits at most two seconds in all, then throws
    /// <see cref="System.Data.DBConcurrencyException"/> and <c>TransactionBehavior</c> repeats the command.
    /// </remarks>
    public Task LockAsync(IEnumerable<TId> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return _unitOfWork.LockAsync(typeof(TAgg), ids.Cast<object>(), ct);
    }
}

/// <summary>
/// A read model kept in an <see cref="InMemoryUnitOfWork"/> (ADR-045): one row per <typeparamref name="TKey"/>, not an
/// aggregate. A row written here lands with the commit of the unit of work and is dropped by its rollback, as a row of
/// a table written in the transaction of the command; until then only this unit of work sees it. Derive from it to
/// stand in for the port your projection writes through and your query reads:
/// <code>
/// sealed class InMemoryCustomerOrders(InMemoryUnitOfWork unitOfWork)
///     : InMemoryReadModel&lt;CustomerId, CustomerOrders&gt;(unitOfWork), ICustomerOrdersStore
/// {
///     public Task&lt;CustomerOrders?&gt; FindAsync(CustomerId customer, CancellationToken ct) =&gt; Task.FromResult(Find(customer));
///
///     public void Save(CustomerOrders orders) =&gt; Save(new CustomerId(orders.CustomerId), orders);
/// }
/// </code>
/// </summary>
/// <typeparam name="TKey">The key of a row.</typeparam>
/// <typeparam name="TModel">The row; one "table" per model type.</typeparam>
public class InMemoryReadModel<TKey, TModel>
    where TKey : notnull
    where TModel : class
{
    private readonly InMemoryUnitOfWork _unitOfWork;

    /// <summary>A read model that reads and writes through <paramref name="unitOfWork"/>.</summary>
    public InMemoryReadModel(InMemoryUnitOfWork unitOfWork)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        _unitOfWork = unitOfWork;
    }

    /// <summary>The row of <paramref name="key"/>: the one this unit of work wrote, otherwise a copy of the committed one; <c>null</c> when there is none.</summary>
    public TModel? Find(TKey key) => (TModel?)_unitOfWork.FindReadModel(typeof(TModel), key);

    /// <summary>The rows this unit of work sees that match <paramref name="predicate"/>.</summary>
    public IReadOnlyList<TModel> Where(Func<TModel, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return [.. _unitOfWork.ReadModelsOf(typeof(TModel)).Cast<TModel>().Where(predicate)];
    }

    /// <summary>Writes the row of <paramref name="key"/>, replacing the one there was; it lands with the commit.</summary>
    public void Save(TKey key, TModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        _unitOfWork.SaveReadModel(typeof(TModel), key, model);
    }

    /// <summary>Removes the row of <paramref name="key"/> with the commit; nothing happens when there is none.</summary>
    public void Remove(TKey key) => _unitOfWork.SaveReadModel(typeof(TModel), key, null);
}

/// <summary>DI registration of the in-memory persistence.</summary>
public static class InMemoryPersistenceServiceCollectionExtensions
{
    /// <summary>
    /// Registers an <see cref="InMemoryStore"/> (singleton) and an <see cref="InMemoryUnitOfWork"/> per scope, also as
    /// <see cref="IUnitOfWork"/> and <see cref="IIntegrationEventPublisher"/>: an integration event leaves with the
    /// commit into <see cref="InMemoryStore.Published"/>, and a refused command publishes nothing. Register repositories derived from <see cref="InMemoryRepository{TAgg,TId}"/> as scoped,
    /// and wrap commands in a transaction: <c>AddKotoApplication(o =&gt; o.AddTransactionBehavior(), …)</c>.
    /// </summary>
    public static IServiceCollection AddKotoInMemoryPersistence(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<InMemoryStore>();
        services.TryAddScoped<DomainEventDispatcher>();
        services.TryAddScoped(sp => new InMemoryUnitOfWork(
            sp.GetRequiredService<InMemoryStore>(), sp.GetRequiredService<DomainEventDispatcher>()));
        services.TryAddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>());
        services.TryAddScoped<IIntegrationEventPublisher>(sp => sp.GetRequiredService<InMemoryUnitOfWork>());
        return services;
    }
}
