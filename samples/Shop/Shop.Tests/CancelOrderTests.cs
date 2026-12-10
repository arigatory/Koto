using AwesomeAssertions;
using Koto.Application;
using Koto.Testing.Assertions;
using Koto.Testing.Fakes;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Tests;

/// <summary>A use case is tested through its handler, with a fake repository in place of the database.</summary>
public class CancelOrderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository
    {
        public Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default) =>
            throw new NotSupportedException("Cancelling an order finds no orders.");
    }

    private readonly FakeOrders _orders = new();

    private CancelOrderHandler HandlerAt(DateTimeOffset now) => new(_orders, new Clock(now));

    private Order AnOrderPlacedAtNoon()
    {
        var line = OrderLine.Create("Green tea", quantity: 2).Value;
        var order = Order.Place(CustomerId.New(), [line], Noon).Value;
        _orders.Add(order);
        return order;
    }

    [Fact]
    public async Task Cancels_the_order()
    {
        var order = AnOrderPlacedAtNoon();

        var result = await HandlerAt(Noon.AddMinutes(5)).HandleAsync(new CancelOrderCommand(order.Id.Value, "Changed my mind"));

        result.Should().BeSuccess();
        order.IsCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task Says_which_rule_was_broken()
    {
        var order = AnOrderPlacedAtNoon();

        var result = await HandlerAt(Noon.AddHours(1)).HandleAsync(new CancelOrderCommand(order.Id.Value, "Too late"));

        result.Should().BeFailureWith<CancellationWindowClosed>();
    }

    [Fact]
    public async Task Refuses_an_unknown_order()
    {
        var unknown = Guid.NewGuid();

        var result = await HandlerAt(Noon).HandleAsync(new CancelOrderCommand(unknown, "Whatever"));

        result.Should().BeFailureWith<OrderNotFound>().Which.OrderId.Should().Be(unknown);
    }
}
