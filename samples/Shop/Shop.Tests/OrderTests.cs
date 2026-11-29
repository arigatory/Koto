using AwesomeAssertions;
using Koto.Testing.Assertions;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Tests;

public class OrderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly CustomerId Ann = CustomerId.New();

    private static IReadOnlyList<OrderLine> Lines(int count) =>
        [.. Enumerable.Range(1, count).Select(number => OrderLine.Create($"Tea #{number}", quantity: 1).Value)];

    private static Order OrderPlacedAtNoon() => Order.Place(Ann, Lines(1), Noon).Value;

    // ── Placing ────────────────────────────────────────────────────────────────

    [Fact]
    public void An_order_needs_at_least_one_line()
    {
        Order.Place(Ann, Lines(0), Noon).Should().BeFailureWith<OrderHasNoLines>();
    }

    [Fact]
    public void An_order_holds_at_most_twenty_lines()
    {
        Order.Place(Ann, Lines(20), Noon).Should().BeSuccess();

        Order.Place(Ann, Lines(21), Noon).Should().BeFailureWith<OrderHasTooManyLines>()
            .Which.MaxLines.Should().Be(20);
    }

    [Fact]
    public void Placing_an_order_raises_OrderPlaced()
    {
        var order = Order.Place(Ann, Lines(2), Noon).Value;

        order.Should().HaveRaised<OrderPlacedDomainEvent>().Which.CustomerId.Should().Be(Ann);
    }

    // ── Cancelling ─────────────────────────────────────────────────────────────

    #region snippet:test
    [Fact]
    public void An_order_can_be_cancelled_for_thirty_minutes()
    {
        var order = OrderPlacedAtNoon();

        order.Cancel("Changed my mind", now: Noon.AddMinutes(30)).Should().BeSuccess();

        order.IsCancelled.Should().BeTrue();
        order.Should().HaveRaised<OrderCancelledDomainEvent>().Which.Reason.Should().Be("Changed my mind");
    }

    #region snippet:test-window
    [Fact]
    public void An_order_cannot_be_cancelled_once_the_window_has_closed()
    {
        var order = OrderPlacedAtNoon();

        order.Cancel("Too late", now: Noon.AddMinutes(31)).Should().BeFailureWith<CancellationWindowClosed>()
            .Which.ClosedAt.Should().Be(Noon.AddMinutes(30));

        order.IsCancelled.Should().BeFalse();
        order.Should().NotHaveRaised<OrderCancelledDomainEvent>();
    }
    #endregion

    [Fact]
    public void An_order_cannot_be_cancelled_twice()
    {
        var order = OrderPlacedAtNoon();
        order.Cancel("Changed my mind", Noon).Should().BeSuccess();

        order.Cancel("Again", Noon).Should().BeFailureWith<OrderAlreadyCancelled>()
            .Which.OrderId.Should().Be(order.Id);
    }
    #endregion
}
