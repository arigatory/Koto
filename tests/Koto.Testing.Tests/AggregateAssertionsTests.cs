using AwesomeAssertions;
using Koto.Testing.Aggregates;
using Koto.Testing.Assertions;
using PureDomain.Accounts;
using PureDomain.Orders;

namespace Koto.Testing.Tests;

/// <summary>What an aggregate raised, asserted on the aggregate itself.</summary>
public class AggregateAssertionsTests
{
    // ── State-based aggregates: DomainEvents ───────────────────────────────────

    [Fact]
    public void HaveRaised_passes_and_gives_the_event()
    {
        var order = Order.Place();

        order.Cancel("changed my mind").Should().BeSuccess();

        order.Should().HaveRaised<OrderCancelledDomainEvent>().Which.Reason.Should().Be("changed my mind");
    }

    [Fact]
    public void HaveRaised_fails_when_nothing_was_raised()
    {
        var act = () => Order.Place().Should().HaveRaised<OrderCancelledDomainEvent>();

        act.Should().Throw<Exception>().WithMessage("*OrderCancelledDomainEvent*no events*");
    }

    [Fact]
    public void HaveRaisedNothing_passes_on_an_untouched_aggregate_and_fails_naming_what_was_raised()
    {
        var order = Order.Place();
        order.Should().HaveRaisedNothing();

        order.Cancel("changed my mind").Should().BeSuccess();
        var act = () => order.Should().HaveRaisedNothing();

        act.Should().Throw<Exception>().WithMessage("*OrderCancelledDomainEvent*");
    }

    [Fact]
    public void A_rejected_operation_is_a_failure_that_raised_nothing()
    {
        var order = Order.Place();
        order.Cancel("changed my mind").Should().BeSuccess();
        order.ClearDomainEvents();

        order.Cancel("again").Should().BeFailureWith<OrderAlreadyCancelled>();
        order.Should().HaveRaisedNothing();
    }

    [Fact]
    public void NotHaveRaised_passes_and_fails()
    {
        var order = Order.Place();
        order.Should().NotHaveRaised<OrderCancelledDomainEvent>();

        order.Cancel("changed my mind").Should().BeSuccess();
        var act = () => order.Should().NotHaveRaised<OrderCancelledDomainEvent>();

        act.Should().Throw<Exception>().WithMessage("*OrderCancelledDomainEvent*");
    }

    [Fact]
    public void The_usual_object_assertions_still_work_on_an_aggregate()
    {
        var order = Order.Place();

        order.Should().NotBeNull().And.BeSameAs(order);
        order.Should().Be(order);
        order.Should().BeOfType<Order>();
    }

    // ── Event-sourced aggregates: UncommittedEvents ────────────────────────────

    [Fact]
    public void HaveRaised_reads_the_uncommitted_events_of_an_event_sourced_aggregate()
    {
        var account = Given.History<Account>(new AccountOpened(new AccountId(Guid.NewGuid())));

        account.Deposit(5);

        account.Should().HaveRaised<CoinsDeposited>().Which.Amount.Should().Be(5);
        account.Should().NotHaveRaised<CoinsWithdrawn>();
    }

    [Fact]
    public void HaveRaised_with_a_condition_picks_the_matching_event_among_several()
    {
        var account = Given.History<Account>(new AccountOpened(new AccountId(Guid.NewGuid())));

        account.Deposit(5);
        account.Deposit(7);

        account.Should().HaveRaised<CoinsDeposited>(e => e.Amount == 7).Which.Amount.Should().Be(7);
    }

    [Fact]
    public void HaveRaised_with_a_condition_fails_when_no_event_satisfies_it()
    {
        var account = Given.History<Account>(new AccountOpened(new AccountId(Guid.NewGuid())));
        account.Deposit(5);

        var act = () => account.Should().HaveRaised<CoinsDeposited>(e => e.Amount == 7);

        act.Should().Throw<Exception>().WithMessage("*CoinsDeposited*condition*");
    }
}
