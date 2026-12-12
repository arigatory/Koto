using Bonus.Domain.Withdrawals;
using Bonus.Partner;
using Bonus.Worker.Partner;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bonus.Tests;

/// <summary>What the saga needs from a partner's contract, pinned on the fake one through the worker's client.</summary>
public sealed class FakePartnerTests : IAsyncDisposable
{
    private readonly WebApplicationFactory<Programme> _host = new();
    private readonly Programme _partner;
    private readonly PartnerClient _client;
    private readonly Guid _key = Guid.NewGuid(), _ann = Guid.NewGuid();

    public FakePartnerTests()
    {
        _partner = _host.Services.GetRequiredService<Programme>();
        _client = new PartnerClient(_host.CreateClient());
        _partner.Enroll(_ann, 50);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private int Theirs => _partner.Read().Spendable;

    [Fact]
    public async Task A_key_is_applied_once_and_a_repeat_gets_the_same_answer()
    {
        var first = await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default);
        var again = await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default);

        first.IsSuccess.Should().BeTrue();
        again.IsSuccess.Should().BeTrue();
        Theirs.Should().Be(90);
    }

    [Fact]
    public async Task A_refusal_is_kept_under_the_key_even_when_its_reason_is_gone()
    {
        var stranger = Guid.NewGuid();
        (await _client.CreditAsync(_key, stranger, 40, Reward.Miles, default)).FirstError.Code.Should().Be(Programme.MemberNotEnrolled);

        _partner.Enroll(stranger, 0);

        (await _client.CreditAsync(_key, stranger, 40, Reward.Miles, default)).FirstError.Code.Should().Be(Programme.MemberNotEnrolled);
        Theirs.Should().Be(50);
    }

    [Fact]
    public async Task A_cancellation_takes_the_credit_back_and_forbids_the_key()
    {
        (await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default)).IsSuccess.Should().BeTrue();

        (await _client.CancelCreditAsync(_key, default)).IsSuccess.Should().BeTrue();
        (await _client.CancelCreditAsync(_key, default)).IsSuccess.Should().BeTrue();

        Theirs.Should().Be(50);
        (await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default)).FirstError.Code.Should().Be(Programme.CreditCancelled);
    }

    [Fact]
    public async Task A_cancellation_of_a_key_the_partner_has_not_seen_succeeds_and_forbids_it()
    {
        (await _client.CancelCreditAsync(_key, default)).IsSuccess.Should().BeTrue();

        (await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default)).FirstError.Code.Should().Be(Programme.CreditCancelled);
        Theirs.Should().Be(50);
    }

    [Fact]
    public async Task A_cancellation_of_spent_miles_is_rejected_every_time()
    {
        (await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default)).IsSuccess.Should().BeTrue();
        _partner.MembersSpendAtOnce = true;
        (await _client.CancelCreditAsync(_key, default)).FirstError.Code.Should().Be(Programme.CreditAlreadySpent);

        _partner.MembersSpendAtOnce = false;

        (await _client.CancelCreditAsync(_key, default)).FirstError.Code.Should().Be(Programme.CreditAlreadySpent);
        Theirs.Should().Be(90);
    }

    [Fact]
    public async Task A_gift_card_is_not_cancelled()
    {
        (await _client.CreditAsync(_key, _ann, 40, Reward.GiftCard, default)).IsSuccess.Should().BeTrue();

        (await _client.CancelCreditAsync(_key, default)).FirstError.Code.Should().Be(Programme.CreditCannotBeCancelled);
        Theirs.Should().Be(90);
    }

    [Fact]
    public async Task A_release_gives_the_held_points_back_and_forbids_the_key_also_one_not_seen_yet()
    {
        Guid held = Guid.NewGuid(), unseen = Guid.NewGuid();
        (await _client.HoldAsync(held, _ann, 30, default)).IsSuccess.Should().BeTrue();
        Theirs.Should().Be(20);

        (await _client.ReleaseHoldAsync(held, default)).IsSuccess.Should().BeTrue();
        (await _client.ReleaseHoldAsync(unseen, default)).IsSuccess.Should().BeTrue();

        Theirs.Should().Be(50);
        (await _client.HoldAsync(held, _ann, 30, default)).FirstError.Code.Should().Be(Programme.HoldReleased);
        (await _client.HoldAsync(unseen, _ann, 30, default)).FirstError.Code.Should().Be(Programme.HoldReleased);
    }

    [Fact]
    public async Task Down_it_does_nothing_and_losing_answers_it_does_the_work()
    {
        _partner.FailBefore = 1;
        (await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default)).FirstError.Code.Should().Be("general.remote.upstream-unavailable");
        Theirs.Should().Be(50);

        (_partner.FailBefore, _partner.LoseAnswer) = (0, 1);
        (await _client.CreditAsync(_key, _ann, 40, Reward.Miles, default)).FirstError.Code.Should().Be("general.remote.upstream-unavailable");
        Theirs.Should().Be(90);
    }
}
