using Koto.Application;
using Koto.Domain;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Application.Customers;

// Rules over two aggregates: when an order is placed or cancelled, its customer counts it. The handlers run in the
// transaction of the command that placed or cancelled the order, so the order and the count are saved together, and a
// customer who already has too many open orders refuses the order itself.

#region snippet:domain-event-handler
public sealed class CountTheOpenOrder(ICustomerRepository customers) : IDomainEventHandler<OrderPlacedDomainEvent>
{
    public async Task<AppResult> HandleAsync(OrderPlacedDomainEvent placed, CancellationToken ct)
    {
        var customer = await customers.GetByIdAsync(placed.CustomerId, ct);
        if (customer is null) return new CustomerNotFound(placed.CustomerId.Value);

        return customer.TakeOrder();
    }
}
#endregion

public sealed class FreeTheOrderSlot(ICustomerRepository customers, IOrderRepository orders)
    : IDomainEventHandler<OrderCancelledDomainEvent>
{
    public async Task<AppResult> HandleAsync(OrderCancelledDomainEvent cancelled, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(cancelled.OrderId, ct);
        if (order is null) return new OrderNotFound(cancelled.OrderId.Value);
        var customer = await customers.GetByIdAsync(order.CustomerId, ct);
        if (customer is null) return new CustomerNotFound(order.CustomerId.Value);

        customer.ReleaseOrder();
        return Result.Ok;
    }
}
