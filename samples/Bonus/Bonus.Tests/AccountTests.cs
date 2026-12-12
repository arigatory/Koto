using Bonus.Domain.Accounts;
using Koto.Testing.Assertions;

namespace Bonus.Tests;

public sealed class AccountTests
{
    private static Points P(int n) => Points.Create(n).Should().BeSuccess().Which;
    private static Account AccountWith(int points) => Account.Open(AccountId.New(), P(points));

    [Fact]
    public void An_account_cannot_send_more_points_than_it_holds()
    {
        var account = AccountWith(10);

        account.Send(P(11)).Should().BeFailureWith<NotEnoughPoints>().Which.Balance.Should().Be(10);
        account.Balance.Should().Be(10);
    }

    [Fact]
    public void An_account_can_send_every_point_it_holds()
    {
        var account = AccountWith(10);

        account.Send(P(10)).Should().BeSuccess();
        account.Balance.Should().Be(0);
    }

    [Fact]
    public void A_frozen_account_cannot_send()
    {
        var account = AccountWith(10);
        account.Freeze().Should().BeSuccess();

        account.Send(P(1)).Should().BeFailureWith<FrozenAccountCannotSend>().Which.AccountId.Should().Be(account.Id);
        account.Balance.Should().Be(10);
    }

    [Fact]
    public void A_frozen_account_cannot_receive()
    {
        var account = AccountWith(10);
        account.Freeze().Should().BeSuccess();

        account.Receive(P(1)).Should().BeFailureWith<FrozenAccountCannotReceive>();
        account.Balance.Should().Be(10);
    }

    [Fact]
    public void A_frozen_account_still_takes_back_the_points_of_a_refused_withdrawal()
    {
        var account = AccountWith(10);
        account.Freeze().Should().BeSuccess();

        account.TakeBack(P(5));
        account.Balance.Should().Be(15);
    }

    [Fact]
    public void An_account_is_frozen_once()
    {
        var account = AccountWith(10);
        account.Freeze().Should().BeSuccess();

        account.Freeze().Should().BeFailureWith<AccountAlreadyFrozen>();
    }

    [Fact]
    public void Only_a_frozen_account_can_be_unfrozen()
    {
        AccountWith(10).Unfreeze().Should().BeFailureWith<AccountNotFrozen>();
    }

    [Fact]
    public void Only_a_positive_number_of_points_moves()
    {
        Points.Create(0).Should().BeFailureWith<PointsMustBePositive>().Which.Count.Should().Be(0);
    }
}
