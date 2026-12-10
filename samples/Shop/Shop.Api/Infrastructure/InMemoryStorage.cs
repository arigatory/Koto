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
// A real service derives its context from KotoDbContext and calls AddKotoEFCore<TContext>() — the handlers stay
// exactly as they are, and the database keeps every command apart.

internal sealed class ShopStore
{
    public SemaphoreSlim Writer { get; } = new(1, 1);

    public ConcurrentDictionary<CustomerId, Customer> Customers { get; } = new();

    public ConcurrentDictionary<OrderId, Order> Orders { get; } = new();
}

internal sealed class ShopUnitOfWork(ShopStore store) : IUnitOfWork
{
    private readonly List<(IHasDomainEvents Aggregate, Action Write)> _writes = [];

    public bool HasActiveTransaction { get; private set; }

    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        await store.Writer.WaitAsync(ct);
        HasActiveTransaction = true;
    }

    public Task CommitAsync(CancellationToken ct = default)
    {
        foreach (var (aggregate, write) in _writes)
        {
            write();
            // Nothing in the sample listens to domain events; a real unit of work hands them to the outbox here.
            aggregate.ClearDomainEvents();
        }

        return End();
    }

    public Task RollbackAsync(CancellationToken ct = default) => End();

    public void OnCommit(IHasDomainEvents aggregate, Action write) => _writes.Add((aggregate, write));

    private Task End()
    {
        _writes.Clear();
        if (HasActiveTransaction)
        {
            HasActiveTransaction = false;
            store.Writer.Release();
        }

        return Task.CompletedTask;
    }
}

internal sealed class InMemoryCustomers(ShopStore store, ShopUnitOfWork unitOfWork) : ICustomerRepository
{
    public Task<Customer?> GetByIdAsync(CustomerId id, CancellationToken ct = default) =>
        Task.FromResult(store.Customers.GetValueOrDefault(id));

    public void Add(Customer customer) => unitOfWork.OnCommit(customer, () => store.Customers[customer.Id] = customer);

    public void Delete(Customer customer) => unitOfWork.OnCommit(customer, () => store.Customers.TryRemove(customer.Id, out _));

    public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
        Task.FromResult(store.Customers.Values.Any(customer => customer.Email == email));
}

internal sealed class InMemoryOrders(ShopStore store, ShopUnitOfWork unitOfWork) : IOrderRepository
{
    public Task<Order?> GetByIdAsync(OrderId id, CancellationToken ct = default) =>
        Task.FromResult(store.Orders.GetValueOrDefault(id));

    public void Add(Order order) => unitOfWork.OnCommit(order, () => store.Orders[order.Id] = order);

    public void Delete(Order order) => unitOfWork.OnCommit(order, () => store.Orders.TryRemove(order.Id, out _));

    public Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default)
    {
        var found = store.Orders.Values.Where(order => cancelled is null || order.IsCancelled == cancelled)
            .OrderByDescending(order => order.PlacedAt).ThenBy(order => order.Id.Value).ToList();
        return Task.FromResult(new PagedList<Order>([.. found.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, found.Count));
    }
}
