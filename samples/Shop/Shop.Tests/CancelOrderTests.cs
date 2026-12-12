using AwesomeAssertions;
using Koto.Testing.Assertions;
using Koto.Testing.Fakes;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Tests;

/// <summary>
/// A use case is tested through its handler, over storage in memory that commits like a database: each step has a unit
/// of work of its own, as each request does, and only a commit stores what the handler changed.
/// </summary>
#region snippet:handler-test
public class CancelOrderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryStore _store = new();

    [Fact]
    public async Task Cancels_the_order()
    {
        var order = await AnOrderPlacedAtNoon();
        var request = new InMemoryUnitOfWork(_store);

        var result = await CancelAt(Noon.AddMinutes(5), request).HandleAsync(new CancelOrderCommand(order.Value, "Changed my mind"));
        await request.CommitAsync();

        result.Should().BeSuccess();
        request.CommittedEvents.Should().ContainSingle().Which.Should().BeOfType<OrderCancelledDomainEvent>();
        (await Stored(order)).IsCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task Says_which_rule_was_broken()
    {
        var order = await AnOrderPlacedAtNoon();

        var result = await CancelAt(Noon.AddHours(1), new InMemoryUnitOfWork(_store)).HandleAsync(new CancelOrderCommand(order.Value, "Too late"));

        result.Should().BeFailureWith<CancellationWindowClosed>();
    }

    [Fact]
    public async Task Refuses_an_unknown_order()
    {
        var unknown = Guid.NewGuid();

        var result = await CancelAt(Noon, new InMemoryUnitOfWork(_store)).HandleAsync(new CancelOrderCommand(unknown, "Whatever"));

        result.Should().BeFailureWith<OrderNotFound>().Which.OrderId.Should().Be(unknown);
    }

    private static CancelOrderHandler CancelAt(DateTimeOffset now, InMemoryUnitOfWork request) =>
        new(new InMemoryOrders(request), new Clock(now));

    private async Task<OrderId> AnOrderPlacedAtNoon()
    {
        var placing = new InMemoryUnitOfWork(_store);
        var order = Order.Place(CustomerId.New(), [OrderLine.Create("Green tea", quantity: 2).Value], Noon).Value;
        new InMemoryOrders(placing).Add(order);
        await placing.CommitAsync();
        return order.Id;
    }

    private async Task<Order> Stored(OrderId id) =>
        (await new InMemoryOrders(new InMemoryUnitOfWork(_store)).GetByIdAsync(id))!;
}
#endregion
