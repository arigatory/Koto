using AwesomeAssertions;
using Koto.Domain;
using Koto.Testing.Aggregates;
using Koto.Testing.Assertions;
using PureDomain.Accounts;

namespace Koto.Testing.Tests;

/// <summary>
/// An event-sourced aggregate is tested the way it lives: given its history, do something, look at the
/// outcome and at what it raised.
/// </summary>
public class GivenHistoryTests
{
    private static readonly AccountId Id = new(Guid.NewGuid());

    [Fact]
    public void History_rebuilds_the_state_and_starts_with_nothing_raised()
    {
        var account = Given.History<Account>(new AccountOpened(Id), new CoinsDeposited(10));

        account.Id.Should().Be(Id);
        account.Balance.Should().Be(10);
        account.Should().HaveRaisedNothing();
    }

    [Fact]
    public void Withdrawing_more_than_the_balance_is_rejected_and_raises_nothing()
    {
        var account = Given.History<Account>(new AccountOpened(Id), new CoinsDeposited(10));

        account.Withdraw(15).Should().BeFailureWith<InsufficientFunds>()
            .Which.Should().Be(new InsufficientFunds(Available: 10, Requested: 15));
        account.Should().HaveRaisedNothing();
    }

    [Fact]
    public void Withdrawing_within_the_balance_raises_CoinsWithdrawn()
    {
        var account = Given.History<Account>(new AccountOpened(Id), new CoinsDeposited(10));

        account.Withdraw(4).Should().BeSuccess();

        account.Should().HaveRaised<CoinsWithdrawn>().Which.Amount.Should().Be(4);
        account.Balance.Should().Be(6);
    }

    [Fact]
    public void An_empty_history_gives_a_blank_aggregate()
    {
        var account = Given.History<Account>();

        account.Balance.Should().Be(0);
        account.Should().HaveRaisedNothing();
    }

    private sealed class HandRolled : IEventSourcedAggregate
    {
        public IReadOnlyList<IDomainEvent> UncommittedEvents => [];
        public void ClearUncommittedEvents() { }
    }

    [Fact]
    public void A_type_that_does_not_derive_from_the_Koto_base_is_refused_with_an_explanation()
    {
        var act = () => Given.History<HandRolled>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*HandRolled*EventSourcedAggregateRoot*");
    }
}
