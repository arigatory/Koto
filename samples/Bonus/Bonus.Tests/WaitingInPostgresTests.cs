using Bonus.Domain.Accounts;
using Bonus.Domain.TopUps;
using Bonus.Domain.Withdrawals;
using Bonus.Worker.Storage;
using Koto.Infrastructure.EFCore;
using Koto.Tests.Shared;
using Microsoft.EntityFrameworkCore;

namespace Bonus.Tests;

/// <summary>
/// The guarantee of the saga is that the job finds everything that waits. This is the worker's own query, in a real
/// PostgreSQL: it returns exactly the waiting ones, page by page without a loss or a repeat, and counts the overdue.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class WaitingInPostgresTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly Points Five = Points.Create(5).Value;
    private readonly AccountId _ann = AccountId.New();
    private BonusDb _db = null!;

    public async Task InitializeAsync()
    {
        _db = new BonusDb(new DbContextOptionsBuilder<BonusDb>().UseNpgsql(await TestPostgres.CreateDatabaseAsync()).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private WithdrawalRepository Withdrawals => new(new RepositoryContext<BonusDb>(_db), _db);

    private TopUpRepository TopUps => new(new RepositoryContext<BonusDb>(_db), _db);

    private async Task<Guid> Saved(Reward reward, Action<Withdrawal> then, DateTimeOffset? requestedAt = null)
    {
        var withdrawal = Withdrawal.Request(new WithdrawalId(Guid.NewGuid()), _ann, Five, reward, requestedAt ?? Noon);
        then(withdrawal);
        withdrawal.ClearDomainEvents();   // only the state is stored here: the handlers are the scenarios' business
        _db.Withdrawals.Add(withdrawal);
        await _db.SaveChangesAsync();
        return withdrawal.Id.Value;
    }

    private async Task<Guid> Saved(Action<TopUp> then, DateTimeOffset? requestedAt = null)
    {
        var topUp = TopUp.Request(new TopUpId(Guid.NewGuid()), Account.Open(_ann, Five), Five, requestedAt ?? Noon).Value;
        then(topUp);
        topUp.ClearDomainEvents();
        _db.TopUps.Add(topUp);
        await _db.SaveChangesAsync();
        return topUp.Id.Value;
    }

    [Fact]
    public async Task The_job_finds_a_withdrawal_in_every_state_that_waits_and_in_no_other()
    {
        var awaiting = await Saved(Reward.GiftCard, _ => { });
        var cancelling = await Saved(Reward.Miles, w => _ = w.StartCancelling());
        await Saved(Reward.Miles, w => _ = w.ConfirmCredit());
        await Saved(Reward.Miles, w => _ = w.Refuse("partner.member.not-enrolled"));
        await Saved(Reward.Miles, w => { _ = w.StartCancelling(); _ = w.ConfirmCancel(); });
        await Saved(Reward.Miles, w => { _ = w.StartCancelling(); _ = w.RejectCancel(); });

        var waiting = await Withdrawals.WaitingAsync(after: null, take: 100, default);

        waiting.Select(w => (w.WithdrawalId, w.Status)).Should().BeEquivalentTo(
            [(awaiting, WithdrawalStatus.AwaitingPartner), (cancelling, WithdrawalStatus.Cancelling)]);
        waiting.Single(w => w.WithdrawalId == awaiting).Should().BeEquivalentTo(
            new { AccountId = _ann.Value, Points = 5, Reward = Reward.GiftCard, RequestedAt = Noon });
    }

    [Fact]
    public async Task The_job_finds_a_top_up_that_awaits_its_hold_or_its_release_and_no_other()
    {
        var awaiting = await Saved(_ => { });
        var expired = await Saved(t => _ = t.Expire());
        var heldLate = await Saved(t => { _ = t.Expire(); _ = t.ConfirmRelease(); _ = t.ConfirmHold(); });
        await Saved(t => _ = t.ConfirmHold());
        await Saved(t => _ = t.Refuse("partner.member.not-enough-points"));
        await Saved(t => { _ = t.Expire(); _ = t.ConfirmRelease(); });

        var waiting = await TopUps.WaitingAsync(after: null, take: 100, default);

        waiting.Select(t => (t.TopUpId, t.ReleasePending)).Should().BeEquivalentTo([(awaiting, false), (expired, true), (heldLate, true)]);
    }

    [Fact]
    public async Task Pages_cut_by_the_id_lose_nothing_and_repeat_nothing()
    {
        var saved = new List<Guid>();
        for (var n = 0; n < 7; n++) saved.Add(await Saved(Reward.Miles, w => { if (n % 2 == 1) _ = w.StartCancelling(); }));
        for (var n = 0; n < 3; n++) await Saved(Reward.Miles, w => _ = w.ConfirmCredit());   // between the waiting ones, by id

        var read = new List<Guid>();
        Guid? after = null;
        while (true)
        {
            var page = await Withdrawals.WaitingAsync(after, take: 3, default);
            read.AddRange(page.Select(w => w.WithdrawalId));
            if (page.Count < 3) break;
            after = page[^1].WithdrawalId;
        }

        read.Should().BeEquivalentTo(saved).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Pages_of_top_ups_cut_by_the_id_lose_nothing_and_repeat_nothing()
    {
        var saved = new List<Guid>();
        for (var n = 0; n < 7; n++) saved.Add(await Saved(t => { if (n % 2 == 1) _ = t.Expire(); }));
        for (var n = 0; n < 3; n++) await Saved(t => _ = t.ConfirmHold());

        var read = new List<Guid>();
        Guid? after = null;
        while (true)
        {
            var page = await TopUps.WaitingAsync(after, take: 3, default);
            read.AddRange(page.Select(t => t.TopUpId));
            if (page.Count < 3) break;
            after = page[^1].TopUpId;
        }

        read.Should().BeEquivalentTo(saved).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Only_what_waits_since_before_the_deadline_is_counted_for_a_person()
    {
        var early = Noon.AddMinutes(-10);
        await Saved(Reward.GiftCard, _ => { }, early);
        await Saved(Reward.Miles, w => _ = w.StartCancelling(), early);
        await Saved(Reward.Miles, w => _ = w.ConfirmCredit(), early);   // not waiting
        await Saved(Reward.GiftCard, _ => { });                         // waiting, and not yet late
        await Saved(_ => { }, early);
        await Saved(t => _ = t.Expire(), early);
        await Saved(t => _ = t.ConfirmHold(), early);
        await Saved(_ => { });

        (await Withdrawals.CountWaitingSinceAsync(before: Noon.AddMinutes(-2), default)).Should().Be(2);
        (await TopUps.CountWaitingSinceAsync(before: Noon.AddMinutes(-2), default)).Should().Be(2);
        (await Withdrawals.CountWaitingSinceAsync(before: early, default)).Should().Be(0, "the deadline is passed, not reached");
    }
}
