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
    private readonly List<IIntegrationEvent> _published = [];

    internal object Gate { get; } = new();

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
/// <item><description>it is the transactional outbox of its integration events (<see cref="IIntegrationEventPublisher"/>,
/// <see cref="IIntegrationEventOutbox"/>): an event published in the unit of work leaves with its commit, into
/// <see cref="InMemoryStore.Published"/>, and a rollback drops it;</description></item>
/// <item><description>a rollback discards the changes, the copies and the events: the next read starts over. A failed
/// commit (a conflict, a refusal of a domain event handler) does the same.</description></item>
/// </list>
/// With <c>AddTransactionBehavior()</c> every command commits or rolls back by itself. An aggregate is copied field
/// by field (it needs no constructor, setters or serializer contract); a change is what makes the copy differ from
/// what was read, as a database writes only the rows that changed.
/// </summary>
public sealed class InMemoryUnitOfWork : IUnitOfWork, IIntegrationEventOutbox, IIntegrationEventPublisher
{
    // What this unit of work has read or added, by key: its own instance, and what it was when read.
    private readonly Dictionary<(Type Type, object Id), Tracked> _tracked = [];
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
    public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <inheritdoc/>
    /// <exception cref="System.Data.DBConcurrencyException">
    /// Another unit of work committed one of the changed aggregates after this one read it; nothing is written.
    /// </exception>
    public async Task CommitAsync(CancellationToken ct = default)
    {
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
    }

    private async Task CommitOnceAsync(CancellationToken ct)
    {
        var events = new List<IDomainEvent>();
        if (_domainEvents is not null)
            await _domainEvents.DispatchAsync(_ => Task.FromResult<IReadOnlyList<IDomainEvent>>(TakeRaised(events)), ct).ConfigureAwait(false);
        else
            TakeRaised(events);

        lock (Store.Gate)
        {
            var writes = _tracked.Where(entry => entry.Value.IsWritten).ToList();
            foreach (var (key, tracked) in writes)
            {
                var row = Store.Rows.GetValueOrDefault(key);
                if (tracked.Version is null && row is not null)
                    throw new InvalidOperationException($"{key.Type.Name} {key.Id} is already stored: an aggregate is added once.");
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

            _committedEvents = events;
            Store.Sent.AddRange(_outbox);
            _outbox.Clear();
        }
    }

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
        _outbox.Clear();
        _committedEvents = [];
        return Task.CompletedTask;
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
