using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Assertions;
using PureDomain.Accounts;
using PureDomain.Orders;

namespace Koto.Testing.Tests;

/// <summary>Errors are types (ADR-026), so a test names the rule by its type and reads its data — no code strings.</summary>
public class TypedErrorAssertionsTests
{
    private sealed record CancelledWithRefund(OrderAlreadyCancelled Cause, int RefundCoins) : EnrichedError(Cause);

    private static Order CancelledOrder()
    {
        var order = Order.Place();
        order.Cancel("changed my mind").Should().BeSuccess();
        return order;
    }

    // ── Domain results ─────────────────────────────────────────────────────────

    [Fact]
    public void BeFailureWith_names_the_rule_and_gives_its_data()
    {
        var order = CancelledOrder();

        order.Cancel("again").Should().BeFailureWith<OrderAlreadyCancelled>()
            .Which.OrderId.Should().Be(order.Id);
    }

    [Fact]
    public void BeFailureWith_works_on_a_result_with_a_value_too()
    {
        Result<int> result = new InsufficientFunds(Available: 10, Requested: 15);

        result.Should().BeFailureWith<InsufficientFunds>().Which.Available.Should().Be(10);
    }

    [Fact]
    public void BeFailureWith_fails_on_a_success()
    {
        var act = () => Order.Place().Cancel("first time").Should().BeFailureWith<OrderAlreadyCancelled>();

        act.Should().Throw<Exception>().WithMessage("*OrderAlreadyCancelled*but it succeeded*");
    }

    [Fact]
    public void BeFailureWith_fails_when_the_first_error_is_another_rule_and_says_which()
    {
        var act = () => CancelledOrder().Cancel("again").Should().BeFailureWith<InsufficientFunds>();

        act.Should().Throw<Exception>()
            .WithMessage("*InsufficientFunds*")
            .WithMessage("*OrderAlreadyCancelled*")
            .WithMessage("*orders.order.already-cancelled*");
    }

    [Fact]
    public void BeFailureWith_chains_with_the_other_assertions()
    {
        CancelledOrder().Cancel("again").Should()
            .BeFailureWith<OrderAlreadyCancelled>()
            .And.HaveErrors("orders.order.already-cancelled");
    }

    [Fact]
    public void HaveError_finds_a_rule_that_is_not_the_first()
    {
        Result result = new ErrorList<Error>([new InsufficientFunds(1, 2), new OrderAlreadyCancelled(OrderId.New())]);

        result.Should().HaveError<OrderAlreadyCancelled>();
        result.Should().HaveError<InsufficientFunds>().Which.Requested.Should().Be(2);
    }

    [Fact]
    public void HaveError_fails_listing_the_errors_it_found()
    {
        Result result = new InsufficientFunds(1, 2);

        var act = () => result.Should().HaveError<OrderAlreadyCancelled>();

        act.Should().Throw<Exception>()
            .WithMessage("*OrderAlreadyCancelled*")
            .WithMessage("*wallet.account.insufficient-funds*");
    }

    // ── Application results: the domain error travels inside an EnrichedError ──

    [Fact]
    public void A_handler_result_is_asserted_by_the_domain_error_it_carries()
    {
        var id = OrderId.New();
        AppResult result = new OrderAlreadyCancelled(id);

        result.Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId.Should().Be(id);
    }

    [Fact]
    public void A_field_bound_error_is_found_by_type_and_keeps_its_field()
    {
        AppResult<int> result = new InsufficientFunds(1, 2).ForField("amount");

        result.Should().BeFailureWith<InsufficientFunds>().And.HaveErrorForField("amount");
    }

    [Fact]
    public void A_typed_enrichment_is_found_by_its_own_type_and_by_its_cause()
    {
        var cause = new OrderAlreadyCancelled(OrderId.New());
        AppResult result = new CancelledWithRefund(cause, RefundCoins: 5);

        result.Should().BeFailureWith<CancelledWithRefund>().Which.RefundCoins.Should().Be(5);
        result.Should().BeFailureWith<OrderAlreadyCancelled>().Which.Should().BeSameAs(cause);
    }
}
