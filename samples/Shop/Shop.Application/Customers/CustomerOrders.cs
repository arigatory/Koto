using Koto.Application;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Application.Customers;

// A read model: the orders of a customer at a glance, kept ready, so the query is one read by key. It is refreshed in
// the transaction of the command that changed what it shows, once per commit, however many events asked for it.

#region snippet:read-model
/// <summary>What the shop knows about the orders of one customer, as the client sees it.</summary>
public sealed record CustomerOrders(Guid CustomerId, int Placed, int Open, int Cancelled, DateTimeOffset? LastPlacedAt)
{
    public static CustomerOrders Of(CustomerId customer, IReadOnlyList<Order> orders) => new(
        customer.Value,
        Placed: orders.Count,
        Open: orders.Count(order => !order.IsCancelled),
        Cancelled: orders.Count(order => order.IsCancelled),
        LastPlacedAt: orders.Count == 0 ? null : orders.Max(order => order.PlacedAt));
}

/// <summary>Where the read model is kept: a row per customer.</summary>
public interface ICustomerOrdersStore
{
    Task<CustomerOrders?> FindAsync(CustomerId customer, CancellationToken ct = default);

    void Save(CustomerOrders orders);
}
#endregion

// What makes the read model stale: a registration (a row of zeros), an order placed, an order cancelled. The handler
// only names the customer; the refresh itself runs once, when the command commits.
#region snippet:read-model-request
public sealed class RefreshTheCustomersOrders(IReadModels readModels, IOrderRepository orders)
    : IDomainEventHandler<CustomerRegisteredDomainEvent>,
      IDomainEventHandler<OrderPlacedDomainEvent>,
      IDomainEventHandler<OrderCancelledDomainEvent>
{
    public Task<AppResult> HandleAsync(CustomerRegisteredDomainEvent registered, CancellationToken ct)
    {
        readModels.Refresh<CustomerOrdersProjection, CustomerId>(registered.CustomerId);
        return Task.FromResult(AppResult.Ok);
    }

    public Task<AppResult> HandleAsync(OrderPlacedDomainEvent placed, CancellationToken ct)
    {
        readModels.Refresh<CustomerOrdersProjection, CustomerId>(placed.CustomerId);
        return Task.FromResult(AppResult.Ok);
    }

    public async Task<AppResult> HandleAsync(OrderCancelledDomainEvent cancelled, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(cancelled.OrderId, ct);
        if (order is null) return new OrderNotFound(cancelled.OrderId.Value);

        readModels.Refresh<CustomerOrdersProjection, CustomerId>(order.CustomerId);
        return AppResult.Ok;
    }
}
#endregion

// The projection builds the rows again from the orders as they are in the transaction of the command.
#region snippet:read-model-projection
public sealed class CustomerOrdersProjection(IOrderRepository orders, ICustomerOrdersStore store)
    : IReadModelProjection<CustomerId>
{
    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<CustomerId> customers, CancellationToken ct)
    {
        foreach (var customer in customers)
            store.Save(CustomerOrders.Of(customer, await orders.OfCustomerAsync(customer, ct)));

        return AppResult.Ok;
    }
}
#endregion

// The query reads the row and nothing else.
#region snippet:read-model-query
public sealed record GetCustomerOrdersQuery(Guid CustomerId) : IQuery<CustomerOrders>;

public sealed class GetCustomerOrdersHandler(ICustomerOrdersStore store)
    : IQueryHandler<GetCustomerOrdersQuery, CustomerOrders>
{
    public async Task<AppResult<CustomerOrders>> HandleAsync(GetCustomerOrdersQuery query, CancellationToken ct = default)
    {
        var orders = await store.FindAsync(new CustomerId(query.CustomerId), ct);
        if (orders is null) return new CustomerNotFound(query.CustomerId);

        return orders;
    }
}
#endregion
