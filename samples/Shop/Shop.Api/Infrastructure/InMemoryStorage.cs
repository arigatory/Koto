using System.Collections.Concurrent;
using Shop.Application.Customers;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Api.Infrastructure;

// Storage that lives in memory keeps the sample runnable anywhere. A real service derives its context from
// KotoDbContext and calls AddKotoEFCore<TContext>() — the handlers stay exactly as they are.

internal sealed class InMemoryCustomers : ICustomerRepository
{
    private readonly ConcurrentDictionary<CustomerId, Customer> _customers = new();

    public Task<Customer?> GetByIdAsync(CustomerId id, CancellationToken ct = default) =>
        Task.FromResult(_customers.GetValueOrDefault(id));

    public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
        Task.FromResult(_customers.Values.Any(customer => customer.Email == email));

    public void Add(Customer customer) => _customers[customer.Id] = customer;

    public void Delete(Customer customer) => _customers.TryRemove(customer.Id, out _);
}

internal sealed class InMemoryOrders : IOrderRepository
{
    private readonly ConcurrentDictionary<OrderId, Order> _orders = new();

    public Task<Order?> GetByIdAsync(OrderId id, CancellationToken ct = default) =>
        Task.FromResult(_orders.GetValueOrDefault(id));

    public void Add(Order order) => _orders[order.Id] = order;

    public void Delete(Order order) => _orders.TryRemove(order.Id, out _);
}
