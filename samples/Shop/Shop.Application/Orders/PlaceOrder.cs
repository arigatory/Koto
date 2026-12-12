using Koto.Application;
using Koto.Domain;
using Shop.Application.Customers;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

public sealed record PlaceOrderCommand(Guid CustomerId, IReadOnlyList<PlaceOrderLine> Lines) : ICommand<Guid>;

public sealed record PlaceOrderLine(string Product, int Quantity);

public sealed record CustomerNotFound(Guid CustomerId)
    : Error("shop.customer.not-found", "This customer is not registered.");

public sealed class PlaceOrderHandler(ICustomerRepository customers, IOrderRepository orders, TimeProvider clock)
    : ICommandHandler<PlaceOrderCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand command, CancellationToken ct = default)
    {
        var customer = await customers.GetByIdAsync(new CustomerId(command.CustomerId), ct);
        if (customer is null) return new CustomerNotFound(command.CustomerId);

        #region snippet:all-errors
        var lines = Result.Traverse(command.Lines, line => OrderLine.Create(line.Product, line.Quantity));
        if (lines.IsFailure) return lines.Errors.ForField(nameof(command.Lines));
        #endregion

        var placed = Order.Place(customer.Id, lines.Value, clock.GetUtcNow());
        if (placed.IsFailure) return placed.Errors;

        var order = placed.Value;
        orders.Add(order);
        return order.Id.Value;
    }
}
