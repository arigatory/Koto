using System.Collections.Concurrent;
using Shop.WithoutKoto.Domain;

namespace Shop.WithoutKoto.Infrastructure;

public sealed class Customers
{
    private readonly ConcurrentDictionary<Guid, Customer> _customers = new();

    public Task<Customer?> FindAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_customers.GetValueOrDefault(id));

    public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct) =>
        Task.FromResult(_customers.Values.Any(customer => customer.Email == email));

    public void Add(Customer customer) => _customers[customer.Id] = customer;
}

public sealed class Orders
{
    private readonly ConcurrentDictionary<Guid, Order> _orders = new();

    public Task<Order?> FindAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_orders.GetValueOrDefault(id));

    public Task<IReadOnlyList<Order>> FindAllAsync(Func<Order, bool> predicate, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Order>>([.. _orders.Values.Where(predicate)]);

    public void Add(Order order) => _orders[order.Id] = order;
}
