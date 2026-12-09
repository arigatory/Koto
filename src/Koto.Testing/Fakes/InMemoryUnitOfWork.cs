using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Koto.Testing.Fakes;

/// <summary>
/// Aggregates kept in memory, shared by every <see cref="InMemoryUnitOfWork"/> created over it — the "database" of a
/// prototype, a console or a test. Register it once (singleton): <c>services.AddKotoInMemoryPersistence()</c>.
/// </summary>
public sealed class InMemoryStore
{
    internal ConcurrentDictionary<(Type Type, object Id), object> Aggregates { get; } = new();
}

/// <summary>
/// An <see cref="IUnitOfWork"/> over an <see cref="InMemoryStore"/> that behaves like a real one: what
/// <see cref="InMemoryRepository{TAgg,TId}"/> adds or deletes lands in the store on <see cref="CommitAsync"/>, and only
/// this unit of work sees it before that; a commit releases the domain events of every aggregate the unit of work
/// touched (<see cref="CommittedEvents"/>) and clears them, as a real one does after dispatching; a rollback discards
/// the changes and the events. With <c>AddTransactionBehavior()</c> every command commits or rolls back by itself.
/// </summary>
/// <remarks>
/// There is no change tracking: a change made to a loaded aggregate is visible at once and stays after a rollback.
/// A failed domain operation leaves the aggregate untouched, so this matters only for code that changes an
/// aggregate and then fails on purpose.
/// </remarks>
public sealed class InMemoryUnitOfWork : IUnitOfWork
{
    private readonly Dictionary<(Type Type, object Id), object> _added = [];
    private readonly HashSet<(Type Type, object Id)> _deleted = [];
    private readonly List<IHasDomainEvents> _touched = [];
    private IReadOnlyList<IDomainEvent> _committedEvents = [];

    /// <summary>A unit of work over a store of its own — for a test that needs nothing else.</summary>
    public InMemoryUnitOfWork() : this(new InMemoryStore()) { }

    /// <summary>A unit of work over a shared <paramref name="store"/>.</summary>
    public InMemoryUnitOfWork(InMemoryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
    }

    /// <summary>The store this unit of work writes to.</summary>
    public InMemoryStore Store { get; }

    /// <inheritdoc/>
    public bool HasActiveTransaction { get; private set; }

    /// <summary>The domain events released by the last commit, in the order they were raised.</summary>
    public IReadOnlyList<IDomainEvent> CommittedEvents => _committedEvents;

    /// <inheritdoc/>
    public Task BeginTransactionAsync(CancellationToken ct = default)
    {
        HasActiveTransaction = true;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task CommitAsync(CancellationToken ct = default)
    {
        foreach (var (key, aggregate) in _added)
            Store.Aggregates[key] = aggregate;
        foreach (var key in _deleted)
            Store.Aggregates.TryRemove(key, out _);

        var events = new List<IDomainEvent>();
        foreach (var aggregate in _touched)
        {
            events.AddRange(aggregate.DomainEvents);
            aggregate.ClearDomainEvents();
        }

        _committedEvents = events;
        Reset();
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken ct = default)
    {
        foreach (var aggregate in _touched)
            aggregate.ClearDomainEvents();
        _committedEvents = [];
        Reset();
        return Task.CompletedTask;
    }

    private void Reset()
    {
        _added.Clear();
        _deleted.Clear();
        _touched.Clear();
        HasActiveTransaction = false;
    }

    internal void Add(Type type, object id, IHasDomainEvents aggregate)
    {
        _deleted.Remove((type, id));
        _added[(type, id)] = aggregate;
        Touch(aggregate);
    }

    internal void Delete(Type type, object id, IHasDomainEvents aggregate)
    {
        _added.Remove((type, id));
        _deleted.Add((type, id));
        Touch(aggregate);
    }

    internal object? Find(Type type, object id)
    {
        if (_deleted.Contains((type, id)))
            return null;
        if (_added.TryGetValue((type, id), out var added))
            return added;
        if (!Store.Aggregates.TryGetValue((type, id), out var stored))
            return null;
        Touch((IHasDomainEvents)stored);
        return stored;
    }

    internal IEnumerable<object> All(Type type) =>
        Store.Aggregates
            .Where(entry => entry.Key.Type == type && !_deleted.Contains(entry.Key) && !_added.ContainsKey(entry.Key))
            .Select(entry => entry.Value)
            .Concat(_added.Where(entry => entry.Key.Type == type).Select(entry => entry.Value));

    private void Touch(IHasDomainEvents aggregate)
    {
        if (!_touched.Contains(aggregate))
            _touched.Add(aggregate);
    }
}

/// <summary>
/// An <see cref="IRepository{TAgg,TId}"/> kept in an <see cref="InMemoryUnitOfWork"/>. Derive from it to stand in for a
/// repository interface of your own; extra queries read <see cref="All"/>:
/// <code>
/// sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository&lt;Order, OrderId&gt;(unitOfWork), IOrderRepository;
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

    /// <summary>Every aggregate this unit of work sees: the committed ones plus its own uncommitted changes.</summary>
    protected IEnumerable<TAgg> All => _unitOfWork.All(typeof(TAgg)).Cast<TAgg>();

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
    /// <see cref="IUnitOfWork"/>. Register repositories derived from <see cref="InMemoryRepository{TAgg,TId}"/> as scoped,
    /// and wrap commands in a transaction: <c>AddKotoApplication(o =&gt; o.AddTransactionBehavior(), …)</c>.
    /// </summary>
    public static IServiceCollection AddKotoInMemoryPersistence(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<InMemoryStore>();
        services.TryAddScoped(sp => new InMemoryUnitOfWork(sp.GetRequiredService<InMemoryStore>()));
        services.TryAddScoped<IUnitOfWork>(sp => sp.GetRequiredService<InMemoryUnitOfWork>());
        return services;
    }
}
