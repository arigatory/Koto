using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Shop.Application.Customers;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Api.Infrastructure;

// Storage that lives in memory keeps the sample runnable anywhere; it is the sample's own and as small as it can be.
// One command at a time holds the store, and what a command adds or deletes lands on commit. A command works on the
// stored aggregate itself, which is safe here because every rule of the shop refuses before it changes anything.
// The commit hands the domain events to their handlers first (DomainEventDispatcher), as every Koto unit of work does,
// refreshes the read models the command asked for, and "sends" the integration events after it. One command at a time
// holds the store, so two refreshes of one customer never meet: Koto's own units of work lock the key instead. A real service derives its context from KotoDbContext and calls
// AddKotoEFCore<TContext>() — the handlers stay exactly as they are, and the database keeps every command apart.

internal sealed class ShopStore
{
    public SemaphoreSlim Writer { get; } = new(1, 1);

    public ConcurrentDictionary<CustomerId, Customer> Customers { get; } = new();

    public ConcurrentDictionary<OrderId, Order> Orders { get; } = new();

    /// <summary>The read model: a row per customer.</summary>
    public ConcurrentDictionary<CustomerId, CustomerOrders> CustomerOrders { get; } = new();

    /// <summary>What a real service would send to the broker after the commit.</summary>
    public ConcurrentQueue<IIntegrationEvent> Sent { get; } = new();
}

internal sealed class ShopUnitOfWork(ShopStore store, DomainEventDispatcher domainEvents) : IUnitOfWork, IIntegrationEventOutbox
{
    private readonly List<IHasDomainEvents> _touched = [];
    private readonly List<Action> _writes = [];
    private readonly List<IIntegrationEvent> _integrationEvents = [];
    private bool _holdsTheStore;

    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        await store.Writer.WaitAsync(ct);
        _holdsTheStore = true;
    }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        try
        {
            await domainEvents.DispatchAsync(_ => Task.FromResult(TakeRaised()), ct);
            foreach (var write in _writes)
                write();
            foreach (var integrationEvent in _integrationEvents)
                store.Sent.Enqueue(integrationEvent);
        }
        finally
        {
            End();
        }
    }

    public Task RollbackAsync(CancellationToken ct = default)
    {
        End();
        return Task.CompletedTask;
    }

    public void Enqueue(IIntegrationEvent integrationEvent) => _integrationEvents.Add(integrationEvent);

    public void OnCommit(IHasDomainEvents aggregate, Action write)
    {
        Touch(aggregate);
        _writes.Add(write);
    }

    /// <summary>A write that is not an aggregate's: a row of a read model.</summary>
    public void OnCommit(Action write) => _writes.Add(write);

    /// <summary>The aggregates of the type this command read or added.</summary>
    public IEnumerable<T> Touched<T>() => _touched.OfType<T>();

    public T? Touch<T>(T? aggregate) where T : class, IHasDomainEvents
    {
        if (aggregate is not null && !_touched.Contains(aggregate))
            _touched.Add(aggregate);
        return aggregate;
    }

    private IReadOnlyList<IDomainEvent> TakeRaised()
    {
        var raised = _touched.SelectMany(aggregate => aggregate.DomainEvents).ToList();
        foreach (var aggregate in _touched)
            aggregate.ClearDomainEvents();
        return raised;
    }

    private void End()
    {
        foreach (var aggregate in _touched)
            aggregate.ClearDomainEvents();
        _touched.Clear();
        _writes.Clear();
        _integrationEvents.Clear();
        if (_holdsTheStore)
        {
            _holdsTheStore = false;
            store.Writer.Release();
        }
    }
}

internal sealed class ShopIntegrationEvents(ShopUnitOfWork unitOfWork) : IIntegrationEventPublisher
{
    public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken ct = default)
    {
        unitOfWork.Enqueue(integrationEvent);
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryCustomers(ShopStore store, ShopUnitOfWork unitOfWork) : ICustomerRepository
{
    public Task<Customer?> GetByIdAsync(CustomerId id, CancellationToken ct = default) =>
        Task.FromResult(unitOfWork.Touch(store.Customers.GetValueOrDefault(id)));

    public void Add(Customer customer) => unitOfWork.OnCommit(customer, () => store.Customers[customer.Id] = customer);

    public void Delete(Customer customer) => unitOfWork.OnCommit(customer, () => store.Customers.TryRemove(customer.Id, out _));

    public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
        Task.FromResult(store.Customers.Values.Any(customer => customer.Email == email));
}

internal sealed class InMemoryOrders(ShopStore store, ShopUnitOfWork unitOfWork) : IOrderRepository
{
    public Task<Order?> GetByIdAsync(OrderId id, CancellationToken ct = default) =>
        Task.FromResult(unitOfWork.Touch(store.Orders.GetValueOrDefault(id)));

    public void Add(Order order) => unitOfWork.OnCommit(order, () => store.Orders[order.Id] = order);

    public void Delete(Order order) => unitOfWork.OnCommit(order, () => store.Orders.TryRemove(order.Id, out _));

    public Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default)
    {
        var found = store.Orders.Values.Where(order => cancelled is null || order.IsCancelled == cancelled)
            .OrderByDescending(order => order.PlacedAt).ThenBy(order => order.Id.Value).ToList();
        return Task.FromResult(new PagedList<Order>([.. found.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, found.Count));
    }

    // The order the command is placing is not stored yet: the unit of work holds it.
    public Task<IReadOnlyList<Order>> OfCustomerAsync(CustomerId customer, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Order>>(
            [.. store.Orders.Values.Union(unitOfWork.Touched<Order>()).Where(order => order.CustomerId == customer)]);
}

internal sealed class InMemoryCustomerOrders(ShopStore store, ShopUnitOfWork unitOfWork) : ICustomerOrdersStore
{
    public Task<CustomerOrders?> FindAsync(CustomerId customer, CancellationToken ct = default) =>
        Task.FromResult(store.CustomerOrders.GetValueOrDefault(customer));

    public void Save(CustomerOrders orders) =>
        unitOfWork.OnCommit(() => store.CustomerOrders[new CustomerId(orders.CustomerId)] = orders);
}

/// <summary>The codes the sample gives out.</summary>
internal sealed class ShopPromoCodes : IPromoCodes
{
    private static readonly Dictionary<string, PromoCode> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WELCOME10"] = new PromoCode("WELCOME10", DiscountPercent: 10),
    };

    public Task<PromoCode?> FindAsync(string code, CancellationToken ct = default) => Task.FromResult(Codes.GetValueOrDefault(code));
}
