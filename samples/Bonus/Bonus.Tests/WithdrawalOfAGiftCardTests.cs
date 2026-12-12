using Bonus.Domain.Withdrawals;
using Bonus.Partner;

namespace Bonus.Tests;

/// <summary>
/// Kind 3: the partner issues a gift card at once and cannot take it back. The deadline refuses nothing — not knowing
/// and returning the points would give them twice: the job asks under the same key until the partner answers, and a
/// person is told.
/// </summary>
public sealed class WithdrawalOfAGiftCardTests : IAsyncLifetime
{
    private readonly BonusAndPartner _world = new();
    private Guid _ann;

    public async Task InitializeAsync() => _ann = await _world.MemberAsync(ours: 100, theirs: 0);

    public async Task DisposeAsync() => await _world.DisposeAsync();

    private Task<Guid> Withdraw40() => _world.WithdrawAsync(_ann, 40, Reward.GiftCard);

    [Fact]
    public async Task The_message_gets_the_gift_card_issued()
    {
        var withdrawal = await Withdraw40();

        await _world.DeliverMessagesAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        (await _world.OursAsync()).Should().Be(60);
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task The_job_alone_gets_the_gift_card_issued_when_no_message_ever_arrives()
    {
        var withdrawal = await Withdraw40();
        _world.MessagesAreLost();

        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_lost_answer_is_asked_again_under_the_same_key_and_the_card_is_issued_once()
    {
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();
        _world.Theirs.Should().Be(40);
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("awaiting-partner");

        _world.PartnerIsHealthy();
        await _world.DeliverMessagesAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_partner_down_past_the_deadline_is_asked_until_it_answers_and_a_person_is_told(bool messagesArrive)
    {
        _world.PartnerIsDown();
        var withdrawal = await Withdraw40();
        if (messagesArrive) await _world.DeliverMessagesAsync(); else _world.MessagesAreLost();

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();
        await _world.RunJobsAsync();

        // Not refused and not cancelling: the client still reads awaiting-partner, and nothing has come back.
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("awaiting-partner");
        (await _world.OursAsync()).Should().Be(60);
        _world.Alerts.Should().HaveCount(2).And.AllSatisfy(line => line.Should().StartWith("1 withdrawals"));

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_card_the_partner_issued_and_lost_the_answer_is_never_refunded()
    {
        // load/w5.sh in small: the partner issues the card, loses the answer and goes down past the deadline.
        _world.PartnerLosesItsAnswers();
        var withdrawal = await Withdraw40();
        await _world.DeliverMessagesAsync();
        _world.MessagesAreLost();
        _world.PartnerIsDown();

        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();
        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("awaiting-partner");
        (await _world.OursAsync()).Should().Be(60, "the member has the card: returning the points would give them twice");

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();   // asked by the key: the partner answers what it did the first time

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task The_partners_own_refusal_returns_the_points_even_after_the_deadline()
    {
        var stranger = await _world.MemberAsync(ours: 100, theirs: null);
        _world.PartnerIsDown();
        var withdrawal = await _world.WithdrawAsync(stranger, 40, Reward.GiftCard);
        _world.TheDeadlinePasses();
        await _world.RunJobsAsync();
        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("awaiting-partner");

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        var refused = await _world.WithdrawalAsync(withdrawal);
        refused.Status.Should().Be("refused");
        refused.RefusalReason.Should().Be(Programme.MemberNotEnrolled);
        (await _world.OursAsync()).Should().Be(200);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task A_step_cut_short_by_a_crash_is_made_again_and_the_key_is_applied_once()
    {
        var withdrawal = await Withdraw40();
        _world.MessagesAreLost();

        // The call was made and the process died before the command: the job makes the step again.
        (await _world.PartnerClient.CreditAsync(withdrawal, _ann, 40, Reward.GiftCard, default)).IsSuccess.Should().BeTrue();
        await _world.RunJobsAsync();
        await _world.RunJobsAsync();

        (await _world.WithdrawalAsync(withdrawal)).Status.Should().Be("credited");
        _world.Theirs.Should().Be(40);
        await _world.EndsEvenAsync();
    }

    [Fact]
    public async Task More_than_a_page_of_waiting_withdrawals_gets_one_line_a_run_and_every_one_its_step()
    {
        var rich = await _world.MemberAsync(ours: 500, theirs: 0);
        _world.PartnerIsDown();
        for (var n = 0; n < 101; n++) await _world.WithdrawAsync(rich, 1, Reward.GiftCard);   // a page of the job is 100
        _world.MessagesAreLost();
        _world.TheDeadlinePasses();

        await _world.RunJobsAsync();

        _world.Alerts.Should().ContainSingle().Which.Should().StartWith("101 withdrawals");

        _world.PartnerIsHealthy();
        await _world.RunJobsAsync();

        _world.Theirs.Should().Be(101);
        await _world.EndsEvenAsync();
    }
}
