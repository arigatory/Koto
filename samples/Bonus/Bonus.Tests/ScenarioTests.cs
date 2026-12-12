using Bonus.Application.Accounts;
using Bonus.Application.Notices;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Accounts;
using Bonus.Domain.Notices;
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
    public Task<IReadOnlyList<OverdueWithdrawal>> AwaitingSinceAsync(DateTimeOffset before, DateTimeOffset? requestedAfter, int take, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OverdueWithdrawal>>(Where(w => w.Status == WithdrawalStatus.AwaitingPartner && w.RequestedAt < before
                && (requestedAfter == null || w.RequestedAt > requestedAfter))
            .OrderBy(w => w.RequestedAt).Take(take).Select(w => new OverdueWithdrawal(w.Id.Value, w.AccountId.Value, w.RequestedAt)).ToList());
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
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40);
        await _bonus.Succeeds(withdrawal);
        await _bonus.Fails<WithdrawalAlreadyRequested>(withdrawal);

        (await _bonus.Succeeds(new GetWithdrawalQuery(withdrawal.WithdrawalId))).Status.Should().Be("AwaitingPartner");
        (await _bonus.Succeeds(new TotalBalanceQuery())).Should().Be(160);
    }

    [Fact]
    public async Task A_refused_withdrawal_gives_the_points_back()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40);
        await _bonus.Succeeds(withdrawal);

        await _bonus.Succeeds(new RefuseWithdrawalCommand(withdrawal.WithdrawalId, _ann, "partner said no"));
        (await _bonus.Succeeds(new TotalBalanceQuery())).Should().Be(200);
        (await _bonus.Succeeds(new GetWithdrawalQuery(withdrawal.WithdrawalId))).Status.Should().Be("Refused");
    }

    [Fact]
    public async Task A_credited_withdrawal_is_not_refused_later()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40);
        await _bonus.Succeeds(withdrawal);
        await _bonus.Succeeds(new ConfirmPartnerCreditCommand(withdrawal.WithdrawalId));

        await _bonus.Fails<WithdrawalAlreadyCredited>(new RefuseWithdrawalCommand(withdrawal.WithdrawalId, _ann, "deadline"));
    }

    [Fact]
    public async Task An_overdue_withdrawal_is_found_by_the_closing_job()
    {
        await Open();
        var withdrawal = new WithdrawPointsCommand(Guid.NewGuid(), _ann, 40);
        await _bonus.Succeeds(withdrawal);
        _clock.Advance(Withdrawal.PartnerDeadline + TimeSpan.FromSeconds(1));

        (await _bonus.Succeeds(new FindOverdueWithdrawalsQuery(null, 10))).Should().ContainSingle();
    }

    [Fact]
    public async Task An_unknown_withdrawal_is_not_found()
    {
        await _bonus.Fails<WithdrawalNotFound>(new GetWithdrawalQuery(Guid.NewGuid()));
    }
}
