using Bonus.Application.TopUps;
using Bonus.Application.Accounts;
using Bonus.Domain.Accounts;
using Bonus.Domain.TopUps;
using Bonus.Partner;

namespace Bonus.Tests;

/// <summary>
/// Kind 1: the partner only sets the member's points aside (a hold) and the member gets them here once the hold is
/// confirmed. The deadline refuses at once — a hold released late is points that waited, never points twice — and the
/// release is repeated until the partner confirms it.
/// </summary>
public sealed class TopUpTests : IAsyncLifetime
{
    private readonly BonusAndPartner _world = new();
    private Guid _ann;

    public async Task InitializeAsync() => _ann = await _world.MemberAsync(ours: 100, theirs: 50);

    public async Task DisposeAsync() => await _world.DisposeAsync();

    private Task<Guid> TopUp30() => _world.TopUpAsync(_ann, 30);

    [Fact]
    public async Task The_message_gets_the_points_held_and_they_arrive()
    {
        var topUp = await TopUp30();
        (await _world.TopUpAsync(topUp)).Status.Should().Be("awaiting-partner");
        (await _world.OursAsync()).Should().Be(100);

        await _world.DeliverMessagesAsync();

        (await _world.TopUpAsync(topUp)).Status.Should().Be("credited");
        (await _world.OursAsync()).Should().Be(130);
        _world.Theirs.Should().Be(20);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task The_job_alone_tops_up_when_no_message_ever_arrives()
    {
        var topUp = await TopUp30();
        _world.MessagesAreLost();

        await _world.RunJobsAsync();

        (await _world.TopUpAsync(topUp)).Status.Should().Be("credited");
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_lost_answer_is_asked_again_under_the_same_key_and_the_points_are_held_once()
    {
        _world.PartnerLosesItsAnswers();
        var topUp = await TopUp30();
        await _world.DeliverMessagesAsync();

        // The partner holds the points; the service does not know: nothing has arrived here.
        _world.Theirs.Should().Be(20);
        (await _world.TopUpAsync(topUp)).Status.Should().Be("awaiting-partner");
        (await _world.OursAsync()).Should().Be(100);

        _world.PartnerIsHealthy();
        await _world.DeliverMessagesAsync();

        (await _world.TopUpAsync(topUp)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(20);
        (await _world.OursAsync()).Should().Be(130);
        await _world.EndsEvenAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_partner_down_past_the_deadline_is_refused_at_once_and_the_release_is_repeated_until_confirmed(bool messagesArrive)
    {
        _world.PartnerIsDown();
        var topUp = await TopUp30();
        if (messagesArrive) await _world.DeliverMessagesAsync(); else _world.MessagesAreLost();

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();

        var refused = await _world.TopUpAsync(topUp);
        refused.Status.Should().Be("refused");
        refused.RefusalReason.Should().Be(TopUp.DeadlinePassed);
        refused.ReleasePending.Should().BeTrue();

        await _world.RunJobsAsync();   // the partner is still down: the release stays pending
        (await _world.TopUpAsync(topUp)).ReleasePending.Should().BeTrue();

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();
        (await _world.TopUpAsync(topUp)).ReleasePending.Should().BeFalse();

        // The message, retried at last: the partner refuses a hold under the released key.
        await _world.DeliverMessagesAsync();
        (await _world.OursAsync()).Should().Be(100);
        _world.Theirs.Should().Be(50);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_hold_the_partner_placed_and_lost_the_answer_is_released_after_the_deadline()
    {
        _world.PartnerLosesItsAnswers();
        var topUp = await TopUp30();
        await _world.DeliverMessagesAsync();
        _world.MessagesAreLost();
        _world.PartnerIsDown();

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();

        // Refused, and the points wait at the partner: fewer than there were, never more.
        (await _world.TopUpAsync(topUp)).Status.Should().Be("refused");
        (await _world.OursAsync()).Should().Be(100);
        _world.Theirs.Should().Be(20);

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        _world.Theirs.Should().Be(50);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_hold_that_answers_after_the_refusal_is_released_and_nothing_arrives()
    {
        _world.PartnerLosesItsAnswers();
        var topUp = await TopUp30();
        await _world.DeliverMessagesAsync();
        _world.MessagesAreLost();
        _world.PartnerIsHealthy();
        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();   // refused, the release is pending
        await _world.RunJobsAsync();   // released
        (await _world.TopUpAsync(topUp)).ReleasePending.Should().BeFalse();

        // The answer to the hold arrives at last.
        await _world.Bonus.Succeeds(new ConfirmHoldCommand(topUp, _ann));

        var late = await _world.TopUpAsync(topUp);
        late.Status.Should().Be("refused");
        late.ReleasePending.Should().BeTrue("a hold nobody releases would wait for ever");
        (await _world.OursAsync()).Should().Be(100);

        await _world.RunJobsAsync();
        await _world.EndsEvenAsync();
    }

    // The job decides by what it read. Between its reading and its command the message may have recorded the outcome:
    // a command of the job looks at the state, it does not trust the snapshot.
    [Fact]
    public async Task A_deadline_applied_from_a_stale_reading_does_not_refuse_a_top_up_that_was_credited_meanwhile()
    {
        var topUp = await TopUp30();
        _world.TheDeadlinePasses();           // the job has read the top-up: awaiting, overdue

        await _world.DeliverMessagesAsync();  // meanwhile the message's hold is answered and recorded
        await _world.Bonus.Succeeds(new ExpireTopUpCommand(topUp));   // the job's command arrives

        await _world.RunJobsAsync();          // nothing to release: releasing would give the points twice
        (await _world.TopUpAsync(topUp)).Status.Should().Be("credited");
        (await _world.OursAsync()).Should().Be(130);
        _world.Theirs.Should().Be(20);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_refusal_that_arrives_after_the_points_did_changes_nothing()
    {
        var topUp = await TopUp30();
        await _world.DeliverMessagesAsync();

        await _world.Bonus.Succeeds(new RefuseTopUpCommand(topUp, Programme.NotEnoughPoints));

        var credited = await _world.TopUpAsync(topUp);
        credited.Status.Should().Be("credited");
        credited.RefusalReason.Should().BeNull();
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_step_cut_short_by_a_crash_is_made_again_and_the_key_is_applied_once()
    {
        var topUp = await TopUp30();

        // The call was made and the process died before the command: the message comes again.
        (await _world.PartnerClient.HoldAsync(topUp, _ann, 30, default)).IsSuccess.Should().BeTrue();
        await _world.DeliverMessagesAsync();
        await _world.RunJobsAsync();
        await _world.Bonus.Succeeds(new ConfirmHoldCommand(topUp, _ann));   // and a repeat of the outcome

        _world.Theirs.Should().Be(20);
        (await _world.OursAsync()).Should().Be(130);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_refusal_with_the_partners_own_code_leaves_nothing_to_release()
    {
        var topUp = await _world.TopUpAsync(_ann, 80);   // the member has 50 at the partner

        await _world.DeliverMessagesAsync();

        var refused = await _world.TopUpAsync(topUp);
        refused.Status.Should().Be("refused");
        refused.RefusalReason.Should().Be(Programme.NotEnoughPoints);
        refused.ReleasePending.Should().BeFalse();
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_release_that_waits_past_the_deadline_is_reported_to_a_person()
    {
        _world.PartnerIsDown();
        await TopUp30();
        _world.TheDeadlinePasses();

        await _world.RunJobsAsync();   // awaiting past the deadline
        await _world.RunJobsAsync();   // refused, the release is pending and the partner is down

        _world.Alerts.Should().HaveCount(2).And.AllSatisfy(line => line.Should().StartWith("1 top-ups"));
    }

    [Fact]
    public async Task A_top_up_sent_again_is_answered_with_the_top_up_as_it_is_now_and_held_once()
    {
        var topUp = new TopUpPointsCommand(Guid.NewGuid(), _ann, 30);
        (await _world.Bonus.Succeeds(topUp)).Status.Should().Be("awaiting-partner");

        // The answer was lost and the client sends the same request again: the same top-up, one request to the partner.
        (await _world.Bonus.Succeeds(topUp)).Status.Should().Be("awaiting-partner");
        _world.MessagesSent.Should().Be(1);
        await _world.DeliverMessagesAsync();

        (await _world.Bonus.Succeeds(topUp)).Status.Should().Be("credited");
        (await _world.OursAsync()).Should().Be(130);
        _world.Theirs.Should().Be(20);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task Another_top_up_under_the_same_id_is_refused()
    {
        var topUp = new TopUpPointsCommand(Guid.NewGuid(), _ann, 30);
        await _world.Bonus.Succeeds(topUp);
        var bob = await _world.MemberAsync(ours: 10, theirs: 50);

        await _world.Bonus.Fails<TopUpAlreadyRequestedDifferently>(topUp with { Points = 31 });
        await _world.Bonus.Fails<TopUpAlreadyRequestedDifferently>(topUp with { AccountId = bob });
    }

    [Fact]
    public async Task A_top_up_needs_an_account_that_can_receive()
    {
        await _world.Bonus.Fails<AccountNotFound>(new TopUpPointsCommand(Guid.NewGuid(), Guid.NewGuid(), 30));
        await _world.Bonus.Fails<TopUpNotFound>(new GetTopUpQuery(Guid.NewGuid()));

        await _world.Bonus.Succeeds(new FreezeAccountCommand(_ann));
        await _world.Bonus.Fails<FrozenAccountCannotReceive>(new TopUpPointsCommand(Guid.NewGuid(), _ann, 30));
    }
}
