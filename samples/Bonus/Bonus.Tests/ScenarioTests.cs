using Bonus.Application.Accounts;
using Bonus.Application.Notices;
using Bonus.Application.TopUps;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Accounts;
using Bonus.Domain.Notices;
using Bonus.Domain.TopUps;
using Bonus.Domain.Transfers;
using Bonus.Domain.Withdrawals;
using Koto.Application;
using Koto.Testing.Fakes;
using Koto.Testing.Scenarios;
using Microsoft.Extensions.DependencyInjection;

namespace Bonus.Tests;

internal sealed class Accounts(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Account, AccountId>(unitOfWork), IAccountRepository
{
    public Task<int> TotalBalanceAsync(CancellationToken ct) => Task.FromResult(Where(_ => true).Sum(a => a.Balance));
}

internal sealed class Transfers(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Transfer, TransferId>(unitOfWork), ITransferRepository;

internal sealed class Notices(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<TransferNotice, TransferNoticeId>(unitOfWork), ITransferNoticeRepository;

internal sealed class Withdrawals(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Withdrawal, WithdrawalId>(unitOfWork), IWithdrawalRepository
{
    private IEnumerable<Withdrawal> Waiting => Where(w => w.Status is WithdrawalStatus.AwaitingPartner or WithdrawalStatus.Cancelling);

    public Task<IReadOnlyList<WaitingWithdrawal>> WaitingAsync(Guid? after, int take, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WaitingWithdrawal>>(Waiting.Where(w => after is null || w.Id.Value.CompareTo(after.Value) > 0)
            .OrderBy(w => w.Id.Value).Take(take)
            .Select(w => new WaitingWithdrawal(w.Id.Value, w.AccountId.Value, w.Points, w.Reward, w.Status, w.RequestedAt)).ToList());

    public Task<int> CountWaitingSinceAsync(DateTimeOffset before, CancellationToken ct) =>
        Task.FromResult(Waiting.Count(w => w.RequestedAt < before));
}

internal sealed class TopUps(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<TopUp, TopUpId>(unitOfWork), ITopUpRepository
{
    private IEnumerable<TopUp> Waiting => Where(t => t.Status == TopUpStatus.AwaitingHold || t.ReleasePending);

    public Task<IReadOnlyList<WaitingTopUp>> WaitingAsync(Guid? after, int take, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WaitingTopUp>>(Waiting.Where(t => after is null || t.Id.Value.CompareTo(after.Value) > 0)
            .OrderBy(t => t.Id.Value).Take(take)
            .Select(t => new WaitingTopUp(t.Id.Value, t.AccountId.Value, t.Points, t.ReleasePending, t.RequestedAt)).ToList());

    public Task<int> CountWaitingSinceAsync(DateTimeOffset before, CancellationToken ct) =>
        Task.FromResult(Waiting.Count(t => t.RequestedAt < before));
}

internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;
}

public sealed class ScenarioTests
{
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
    private readonly Scenario _bonus;
    private readonly Guid _ann = Guid.NewGuid(), _bob = Guid.NewGuid();

    public ScenarioTests()
    {
        var useCases = typeof(TransferPointsHandler).Assembly;
        var services = new ServiceCollection()
            .AddKotoApplication(o => o.AddTransactionBehavior(), useCases)
            .AddKotoInMemoryPersistence()
            .AddScoped<IAccountRepository, Accounts>()
            .AddScoped<ITransferRepository, Transfers>()
            .AddScoped<ITransferNoticeRepository, Notices>()
            .AddScoped<IWithdrawalRepository, Withdrawals>()
            .AddScoped<ITopUpRepository, TopUps>()
            .AddSingleton<TimeProvider>(_clock);
        _bonus = new Scenario(services.BuildServiceProvider());
    }

    private async Task Open()
    {
        await _bonus.Succeeds(new OpenAccountCommand(_ann, 100));
        await _bonus.Succeeds(new OpenAccountCommand(_bob, 100));
    }

    [Fact]
    public async Task A_transfer_moves_the_points_and_the_sum_stays()
    {
        await Open();
        await _bonus.Succeeds(new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30));

        (await _bonus.Succeeds(new TotalBalanceQuery())).Should().Be(200);
    }

    [Fact]
    public async Task A_transfer_is_made_once_under_its_id()
    {
        await Open();
        var transfer = new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30);
        await _bonus.Succeeds(transfer);

        await _bonus.Fails<TransferAlreadyMade>(transfer);
    }

    [Fact]
    public async Task A_transfer_to_a_frozen_account_is_refused_and_the_sender_keeps_the_points()
    {
        await Open();
        await _bonus.Succeeds(new FreezeAccountCommand(_bob));

        await _bonus.Fails<FrozenAccountCannotReceive>(new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30));
        await _bonus.Fails<FrozenAccountCannotSend>(new TransferPointsCommand(Guid.NewGuid(), _bob, _ann, 30));
        await _bonus.Succeeds(new UnfreezeAccountCommand(_bob));
        await _bonus.Fails<NotEnoughPoints>(new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 101));   // the balance is untouched
        await _bonus.Succeeds(new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 100));
    }

    [Fact]
    public async Task A_transfer_from_an_unknown_account_is_refused()
    {
        await Open();

        await _bonus.Fails<AccountNotFound>(new TransferPointsCommand(Guid.NewGuid(), Guid.NewGuid(), _bob, 30));
    }

    [Fact]
    public async Task A_withdrawal_is_requested_once_and_answered_by_its_id()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40, Reward.Miles);
        (await _bonus.Succeeds(withdrawal)).Status.Should().Be("awaiting-partner");

        // The answer was lost and the client sends the same request again: the same withdrawal, nothing is taken twice.
        (await _bonus.Succeeds(withdrawal)).Status.Should().Be("awaiting-partner");
        (await _bonus.Succeeds(new TotalBalanceQuery())).Should().Be(160);

        await _bonus.Succeeds(new ConfirmCreditCommand(withdrawal.WithdrawalId));
        (await _bonus.Succeeds(withdrawal)).Status.Should().Be("credited");
        (await _bonus.Succeeds(new GetWithdrawalQuery(withdrawal.WithdrawalId))).Status.Should().Be("credited");
    }

    [Fact]
    public async Task Another_withdrawal_under_the_same_id_is_refused()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40, Reward.Miles);
        await _bonus.Succeeds(withdrawal);

        await _bonus.Fails<WithdrawalAlreadyRequestedDifferently>(withdrawal with { Points = 41 });
        await _bonus.Fails<WithdrawalAlreadyRequestedDifferently>(withdrawal with { AccountId = _bob });
        await _bonus.Fails<WithdrawalAlreadyRequestedDifferently>(withdrawal with { Reward = Reward.GiftCard });
        (await _bonus.Succeeds(new TotalBalanceQuery())).Should().Be(160);
    }

    [Fact]
    public async Task A_refused_withdrawal_gives_the_points_back()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40, Reward.Miles);
        await _bonus.Succeeds(withdrawal);

        await _bonus.Succeeds(new RefuseWithdrawalCommand(withdrawal.WithdrawalId, _ann, "partner said no"));
        (await _bonus.Succeeds(new TotalBalanceQuery())).Should().Be(200);
        (await _bonus.Succeeds(new GetWithdrawalQuery(withdrawal.WithdrawalId))).Status.Should().Be("refused");
    }

    [Fact]
    public async Task A_credited_withdrawal_is_not_refused_later()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40, Reward.Miles);
        await _bonus.Succeeds(withdrawal);
        await _bonus.Succeeds(new ConfirmCreditCommand(withdrawal.WithdrawalId));

        await _bonus.Fails<WithdrawalAlreadyCredited>(new RefuseWithdrawalCommand(withdrawal.WithdrawalId, _ann, "deadline"));
    }

    [Fact]
    public async Task A_withdrawal_past_its_deadline_is_counted_for_a_person()
    {
        await Open();
        await _bonus.Succeeds(new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40, Reward.Miles));
        (await _bonus.Succeeds(new CountOverdueWithdrawalsQuery())).Should().Be(0);

        _clock.Advance(Withdrawal.PartnerDeadline + TimeSpan.FromSeconds(1));

        (await _bonus.Succeeds(new CountOverdueWithdrawalsQuery())).Should().Be(1);
        (await _bonus.Succeeds(new FindWaitingWithdrawalsQuery(null, 10))).Should().ContainSingle();
    }

    [Fact]
    public async Task An_unknown_withdrawal_is_not_found()
    {
        await _bonus.Fails<WithdrawalNotFound>(new GetWithdrawalQuery(Guid.NewGuid()));
    }
}
