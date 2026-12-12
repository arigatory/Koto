using Bonus.Domain.Accounts;
using Bonus.Domain.Transfers;
using Bonus.Domain.Withdrawals;
using Koto.Testing.Assertions;

namespace Bonus.Tests;

public sealed class TransferAndWithdrawalTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static Points P(int n) => Points.Create(n).Should().BeSuccess().Which;

    [Fact]
    public void Points_cannot_move_to_the_account_they_come_from()
    {
        var account = AccountId.New();

        Transfer.Make(new TransferId(Guid.NewGuid()), account, account, P(5), Noon)
            .Should().BeFailureWith<TransferToTheSameAccount>().Which.AccountId.Should().Be(account);
    }

    [Fact]
    public void A_transfer_is_announced()
    {
        var made = Transfer.Make(new TransferId(Guid.NewGuid()), AccountId.New(), AccountId.New(), P(5), Noon).Should().BeSuccess().Which;

        made.Should().HaveRaised<TransferMadeDomainEvent>();
    }

    private static Withdrawal Requested() => Withdrawal.Request(new WithdrawalId(Guid.NewGuid()), AccountId.New(), P(5), Noon);

    [Fact]
    public void A_credited_withdrawal_cannot_be_refused()
    {
        var withdrawal = Requested();
        withdrawal.ConfirmCredit().Should().BeSuccess();

        withdrawal.Refuse("late").Should().BeFailureWith<WithdrawalAlreadyCredited>();
        withdrawal.IsCredited.Should().BeTrue();
    }

    [Fact]
    public void A_refused_withdrawal_gives_the_points_back_once()
    {
        var withdrawal = Requested();
        withdrawal.ClearDomainEvents();

        withdrawal.Refuse("partner said no").Should().BeSuccess();
        withdrawal.Refuse("again").Should().BeSuccess();

        withdrawal.DomainEvents.OfType<WithdrawalRefusedDomainEvent>().Should().HaveCount(1);
    }

    [Fact]
    public void A_credit_that_comes_after_the_refusal_is_cancelled_and_the_withdrawal_stays_refused()
    {
        var withdrawal = Requested();
        withdrawal.Refuse("deadline").Should().BeSuccess();

        withdrawal.ConfirmCredit().Should().BeSuccess();

        withdrawal.IsRefused.Should().BeTrue();
        withdrawal.Should().HaveRaised<CreditCameAfterRefusalDomainEvent>();
    }

    [Fact]
    public void A_withdrawal_waits_for_the_partner_until_the_deadline()
    {
        Withdrawal.DeadlineHasPassed(Noon, Noon + Withdrawal.PartnerDeadline).Should().BeFalse();
        Withdrawal.DeadlineHasPassed(Noon, Noon + Withdrawal.PartnerDeadline + TimeSpan.FromSeconds(1)).Should().BeTrue();
    }
}
