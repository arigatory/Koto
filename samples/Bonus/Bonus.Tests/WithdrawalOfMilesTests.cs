using Bonus.Application.Withdrawals;
using Bonus.Domain.Withdrawals;
using Bonus.Partner;

namespace Bonus.Tests;

/// <summary>
/// Kind 2: the partner credits at once and can cancel by the key. What it may already have given the member comes back
/// only after it confirmed the cancellation.
/// </summary>
public sealed class WithdrawalOfMilesTests : IAsyncLifetime
{
    private readonly BonusAndPartner _world = new();
    private Guid _ann;

    public async Task InitializeAsync() => _ann = await _world.MemberAsync(ours: 100, theirs: 0);

    public async Task DisposeAsync() => await _world.DisposeAsync();

    private Task<Guid> Withdraw40() => _world.WithdrawAsync(_ann, 40, Reward.Miles);

    [Fact]
    public async Task The_message_credits_the_miles_at_the_partner()
    {
        var withdrawal = await Withdraw40();
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("awaiting-partner");

        await _world.DeliverMessagesAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        (await _world.OursAsync()).Should().Be(60);
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task The_job_alone_credits_the_miles_when_no_message_ever_arrives()
    {
        var withdrawal = await Withdraw40();
        _world.MessagesAreLost();

        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_lost_answer_is_asked_again_under_the_same_key_and_the_miles_are_credited_once()
    {
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();

        // The partner has credited; the service does not know: it neither confirms nor refuses.
        _world.Theirs.Should().Be(40);
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("awaiting-partner");
        (await _world.OursAsync()).Should().Be(60);

        _world.PartnerIsHealthy();
        await _world.DeliverMessagesAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_partner_down_past_the_deadline_gets_a_cancellation_and_the_points_come_back_when_it_confirms(bool messagesArrive)
    {
        _world.PartnerIsDown();
        var withdrawal = await Withdraw40();
        if (messagesArrive) await _world.DeliverMessagesAsync(); else _world.MessagesAreLost();

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();
        await _world.RunJobsAsync();

        // Cancelling, for as long as the partner is down: nothing has come back.
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("cancelling");
        (await _world.OursAsync()).Should().Be(60);

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        var refused = await _world.WithdrawalAsync(withdrawal);
        refused.Status.Should().Be("refused");
        refused.RefusalReason.Should().Be(Withdrawal.DeadlinePassed);
        (await _world.OursAsync()).Should().Be(100);

        // The message, retried at last: the partner refuses the credit under the cancelled key.
        await _world.DeliverMessagesAsync();
        _world.Theirs.Should().Be(0);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task Miles_the_partner_credited_do_not_come_back_before_it_confirmed_the_cancellation()
    {
        // load/w5.sh in small: the partner credits, loses the answer and goes down past the deadline.
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();
        _world.PartnerIsDown();

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("cancelling");
        _world.Theirs.Should().Be(40);
        (await _world.OursAsync()).Should().Be(60, "the member holds the miles at the partner: returning the points now would give them twice");

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("refused");
        _world.Theirs.Should().Be(0);
        (await _world.OursAsync()).Should().Be(100);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_cancellation_the_partner_rejects_ends_the_withdrawal_as_credited()
    {
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();
        _world.PartnerIsHealthy();
        _world.Partner.MembersSpendAtOnce = true;

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();   // the deadline: cancelling
        await _world.RunJobsAsync();   // the cancellation: rejected, the miles are spent

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        (await _world.OursAsync()).Should().Be(60);
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task After_a_confirmed_cancellation_the_partner_refuses_the_credit_that_was_still_on_its_way()
    {
        var withdrawal = await Withdraw40();   // its message is on its way and arrives last

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();   // cancelling
        await _world.RunJobsAsync();   // the partner has not seen the key: the cancellation succeeds and forbids it
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("refused");
        (await _world.OursAsync()).Should().Be(100);

        await _world.DeliverMessagesAsync();

        _world.Partner.Read().Credits[$"withdrawal-{withdrawal}"].Should().Be("cancelled");
        _world.Theirs.Should().Be(0);
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("refused");
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_credit_that_answers_late_changes_nothing_while_the_withdrawal_is_cancelling()
    {
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();
        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();   // cancelling
        await _world.RunJobsAsync();   // the partner cancels and loses that answer too
        _world.Theirs.Should().Be(0);

        // The answer to the credit arrives at last. Only the answer to the cancellation decides.
        await _world.Bonus.Succeeds(new ConfirmCreditCommand(withdrawal));
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("cancelling");

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("refused");
        (await _world.OursAsync()).Should().Be(100);
        await _world.EndsEvenAsync();
    }

    // The job decides by what it read. Between its reading and its command the message may have recorded the outcome:
    // a command of the job looks at the state, it does not trust the snapshot.
    [Fact]
    public async Task A_cancellation_started_from_a_stale_reading_does_not_return_the_points_of_a_refused_withdrawal_again()
    {
        var stranger = await _world.MemberAsync(ours: 100, theirs: null);
        var withdrawal = await _world.WithdrawAsync(stranger, 40, Reward.Miles);
        _world.TheDeadlinePasses();           // the job has read the withdrawal: awaiting, overdue

        await _world.DeliverMessagesAsync();  // meanwhile the partner refuses with its code: the points are back
        await _world.Bonus.Succeeds(new StartCancellingCommand(withdrawal));   // the job's command arrives

        await _world.RunJobsAsync();
        await _world.RunJobsAsync();
        var refused = await _world.WithdrawalAsync(withdrawal);
        refused.Status.Should().Be("refused");
        refused.RefusalReason.Should().Be(Programme.MemberNotEnrolled);
        (await _world.OursAsync()).Should().Be(200);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_cancellation_started_from_a_stale_reading_does_not_cancel_a_withdrawal_that_was_credited_meanwhile()
    {
        var withdrawal = await Withdraw40();
        _world.TheDeadlinePasses();

        await _world.DeliverMessagesAsync();  // meanwhile the partner credits the miles
        await _world.Bonus.Succeeds(new StartCancellingCommand(withdrawal));

        await _world.RunJobsAsync();
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_step_cut_short_by_a_crash_is_made_again_and_the_key_is_applied_once()
    {
        var withdrawal = await Withdraw40();

        // The call was made and the process died before the command: the message comes again.
        (await _world.PartnerClient.CreditAsync(withdrawal, _ann, 40, Reward.Miles, default)).IsSuccess.Should().BeTrue();
        await _world.DeliverMessagesAsync();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_cancellation_cut_short_by_a_crash_is_made_again_and_the_points_come_back_once()
    {
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();
        _world.PartnerIsHealthy();
        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();   // cancelling

        (await _world.PartnerClient.CancelCreditAsync(withdrawal, default)).IsSuccess.Should().BeTrue();
        await _world.RunJobsAsync();
        await _world.RunJobsAsync();
        await _world.Bonus.Succeeds(new ConfirmCancelCommand(withdrawal, _ann));   // and a repeat of the outcome

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("refused");
        (await _world.OursAsync()).Should().Be(100);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_refusal_with_the_partners_own_code_returns_the_points_at_once()
    {
        var stranger = await _world.MemberAsync(ours: 100, theirs: null);
        var withdrawal = await _world.WithdrawAsync(stranger, 40, Reward.Miles);

        await _world.DeliverMessagesAsync();

        var refused = await _world.WithdrawalAsync(withdrawal);
        refused.Status.Should().Be("refused");
        refused.RefusalReason.Should().Be(Programme.MemberNotEnrolled);
        (await _world.OursAsync()).Should().Be(200);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task Whatever_waits_past_the_deadline_is_reported_to_a_person_in_one_line_a_run()
    {
        _world.PartnerIsDown();
        for (var n = 0; n < 3; n++) await _world.WithdrawAsync(_ann, 30, Reward.Miles);
        await _world.RunJobsAsync();
        _world.Alerts.Should().BeEmpty("nothing is late yet");

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();   // awaiting past the deadline
        await _world.RunJobsAsync();   // cancelling, and the partner is still down

        _world.Alerts.Should().HaveCount(2).And.AllSatisfy(line => line.Should().StartWith("3 withdrawals"));

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();
        await _world.RunJobsAsync();   // nothing waits any more: no new line

        _world.Alerts.Should().HaveCount(3);
        await _world.EndsEvenAsync();
    }
}
