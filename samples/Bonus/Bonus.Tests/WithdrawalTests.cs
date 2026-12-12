using Bonus.Domain.Accounts;
using Bonus.Domain.Withdrawals;
using Koto.Testing.Assertions;

namespace Bonus.Tests;

/// <summary>The rules of a withdrawal, on the aggregate alone.</summary>
public sealed class WithdrawalTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static Points P(int n) => Points.Create(n).Should().BeSuccess().Which;

    private static Withdrawal Requested(Reward reward = Reward.Miles) =>
        Withdrawal.Request(new WithdrawalId(Guid.NewGuid()), AccountId.New(), P(5), reward, Noon);

    [Fact]
    public void A_credited_withdrawal_cannot_be_refused()
    {
        var withdrawal = Requested();
        withdrawal.ConfirmCredit().Should().BeSuccess();

        withdrawal.Refuse("late").Should().BeFailureWith<WithdrawalAlreadyCredited>();
        withdrawal.Status.Should().Be(WithdrawalStatus.Credited);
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
    public void The_deadline_of_miles_starts_the_cancellation_and_gives_nothing_back()
    {
        var withdrawal = Requested(Reward.Miles);
        withdrawal.ClearDomainEvents();

        withdrawal.StartCancelling().Should().BeSuccess();

        withdrawal.Status.Should().Be(WithdrawalStatus.Cancelling);
        withdrawal.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public void The_points_come_back_only_when_the_partner_confirmed_the_cancellation()
    {
        var withdrawal = Requested(Reward.Miles);
        withdrawal.StartCancelling().Should().BeSuccess();

        withdrawal.ConfirmCancel().Should().BeSuccess();
        withdrawal.ConfirmCancel().Should().BeSuccess();

        withdrawal.Status.Should().Be(WithdrawalStatus.Refused);
        withdrawal.RefusalReason.Should().Be(Withdrawal.DeadlinePassed);
        withdrawal.DomainEvents.OfType<WithdrawalRefusedDomainEvent>().Should().HaveCount(1);
    }

    [Fact]
    public void A_cancellation_the_partner_rejected_ends_as_credited()
    {
        var withdrawal = Requested(Reward.Miles);
        withdrawal.StartCancelling().Should().BeSuccess();

        withdrawal.RejectCancel().Should().BeSuccess();

        withdrawal.Status.Should().Be(WithdrawalStatus.Credited);
        withdrawal.Should().NotHaveRaised<WithdrawalRefusedDomainEvent>();
    }

    [Fact]
    public void A_credit_that_answers_late_changes_nothing_while_the_withdrawal_is_cancelling()
    {
        var withdrawal = Requested(Reward.Miles);
        withdrawal.StartCancelling().Should().BeSuccess();

        withdrawal.ConfirmCredit().Should().BeSuccess();

        withdrawal.Status.Should().Be(WithdrawalStatus.Cancelling);
    }

    [Fact]
    public void A_cancellation_confirmed_late_does_not_touch_a_credited_withdrawal()
    {
        var withdrawal = Requested(Reward.Miles);
        withdrawal.ConfirmCredit().Should().BeSuccess();
        withdrawal.ClearDomainEvents();

        withdrawal.ConfirmCancel().Should().BeSuccess();

        withdrawal.Status.Should().Be(WithdrawalStatus.Credited);
        withdrawal.DomainEvents.Should().BeEmpty();
    }

    [Fact]
    public void A_gift_card_cannot_be_cancelled_so_its_withdrawal_goes_on_waiting()
    {
        var withdrawal = Requested(Reward.GiftCard);

        withdrawal.StartCancelling().Should().BeFailureWith<WithdrawalCannotBeCancelled>().Which.Reward.Should().Be(Reward.GiftCard);
        withdrawal.Status.Should().Be(WithdrawalStatus.AwaitingPartner);
    }

    [Fact]
    public void A_withdrawal_waits_for_the_partner_until_the_deadline()
    {
        Withdrawal.DeadlineHasPassed(Noon, Noon + Withdrawal.PartnerDeadline).Should().BeFalse();
        Withdrawal.DeadlineHasPassed(Noon, Noon + Withdrawal.PartnerDeadline + TimeSpan.FromSeconds(1)).Should().BeTrue();
    }

    [Fact]
    public void A_cancellation_does_not_start_once_the_outcome_is_known()
    {
        var credited = Requested();
        credited.ConfirmCredit().Should().BeSuccess();
        var refused = Requested();
        refused.Refuse("partner.member.not-enrolled").Should().BeSuccess();

        credited.StartCancelling().Should().BeSuccess();
        refused.StartCancelling().Should().BeSuccess();

        credited.Status.Should().Be(WithdrawalStatus.Credited);
        refused.Status.Should().Be(WithdrawalStatus.Refused);
    }

    [Fact]
    public void A_rejection_that_arrives_after_the_cancellation_was_confirmed_changes_nothing()
    {
        var withdrawal = Requested();
        withdrawal.StartCancelling().Should().BeSuccess();
        withdrawal.ConfirmCancel().Should().BeSuccess();

        withdrawal.RejectCancel().Should().BeSuccess();

        withdrawal.Status.Should().Be(WithdrawalStatus.Refused);
        withdrawal.RefusalReason.Should().Be(Withdrawal.DeadlinePassed);
    }
}
