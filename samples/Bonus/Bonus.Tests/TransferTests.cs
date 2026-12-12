using Bonus.Application.Accounts;
using Bonus.Application.Contracts;
using Bonus.Application.Notices;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Accounts;
using Bonus.Domain.Transfers;
using Koto.Application;
using Koto.Testing.Assertions;
using Koto.Testing.Fakes;
using Koto.Testing.Scenarios;
using Microsoft.Extensions.DependencyInjection;

namespace Bonus.Tests;

public sealed class TransferTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly Meeting _meeting = new();
    private readonly ServiceProvider _services;
    private readonly Scenario _bonus;
    private readonly Guid _ann = Guid.NewGuid(), _bob = Guid.NewGuid();

    public TransferTests()
    {
        _services = new ServiceCollection()
            .AddKotoApplication(o => o.AddTransactionBehavior(), typeof(TransferPointsHandler).Assembly)
            .AddKotoInMemoryPersistence()
            .AddScoped<IAccountRepository, Accounts>()
            .AddScoped<ITransferRepository>(sp => new TransfersThatWait(new Transfers(sp.GetRequiredService<InMemoryUnitOfWork>()), _meeting))
            .AddScoped<ITransferNoticeRepository, Notices>()
            .AddScoped<IWithdrawalRepository, Withdrawals>()
            .AddSingleton<TimeProvider>(new Clock(Noon))
            .BuildServiceProvider();
        _bonus = new Scenario(_services);
    }

    private async Task Open()
    {
        await _bonus.Succeeds(new OpenAccountCommand(_ann, 100));
        await _bonus.Succeeds(new OpenAccountCommand(_bob, 100));
    }

    private async Task<(int Ann, int Bob)> Balances()
    {
        await using var scope = _services.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountRepository>();
        return ((await accounts.GetByIdAsync(new AccountId(_ann)))!.Balance, (await accounts.GetByIdAsync(new AccountId(_bob)))!.Balance);
    }

    private int Announced() => _services.GetRequiredService<InMemoryStore>().Published.OfType<PointsTransferred>().Count();

    [Fact]
    public void Points_cannot_move_to_the_account_they_come_from()
    {
        var account = AccountId.New();

        Transfer.Make(new TransferId(Guid.NewGuid()), account, account, Points.Create(5).Value, Noon)
            .Should().BeFailureWith<TransferToTheSameAccount>().Which.AccountId.Should().Be(account);
    }

    [Fact]
    public void A_transfer_is_announced()
    {
        var made = Transfer.Make(new TransferId(Guid.NewGuid()), AccountId.New(), AccountId.New(), Points.Create(5).Value, Noon)
            .Should().BeSuccess().Which;

        made.Should().HaveRaised<TransferMadeDomainEvent>();
    }

    [Fact]
    public async Task A_transfer_moves_the_points_and_the_sum_stays()
    {
        await Open();
        await _bonus.Succeeds(new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30));

        (await Balances()).Should().Be((70, 130));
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
    public async Task A_transfer_sent_again_is_answered_as_the_first_time_and_nothing_moves()
    {
        await Open();
        var transfer = new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30);
        await _bonus.Succeeds(transfer);
        await _bonus.Succeeds(new FreezeAccountCommand(_bob));   // what happened since does not change the answer

        await _bonus.Succeeds(transfer);

        (await Balances()).Should().Be((70, 130));
        Announced().Should().Be(1);
    }

    [Theory]
    [InlineData("from")]
    [InlineData("to")]
    [InlineData("points")]
    public async Task The_id_of_a_transfer_cannot_be_used_for_another_one(string differsIn)
    {
        await Open();
        var carl = Guid.NewGuid();
        await _bonus.Succeeds(new OpenAccountCommand(carl, 100));
        var transfer = new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30);
        await _bonus.Succeeds(transfer);

        var other = differsIn switch
        {
            "from" => transfer with { From = carl },
            "to" => transfer with { To = carl },
            _ => transfer with { Points = 31 },
        };
        await _bonus.Fails<TransferAlreadyMadeDifferently>(other);

        (await Balances()).Should().Be((70, 130));
        Announced().Should().Be(1);
    }

    [Fact]
    public async Task Two_copies_of_a_transfer_at_once_are_both_answered_and_the_points_move_once()
    {
        await Open();
        var transfer = new TransferPointsCommand(Guid.NewGuid(), _ann, _bob, 30);
        _meeting.Expect(2);

        var answers = await Task.WhenAll(Task.Run(() => Send(transfer)), Task.Run(() => Send(transfer)));

        answers.Should().AllSatisfy(answer => answer.Should().BeSuccess());
        (await Balances()).Should().Be((70, 130));
        Announced().Should().Be(1);
    }

    private async Task<AppResult> Send(TransferPointsCommand transfer)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(transfer);
    }

    // Two handlers that have both read "there is no such transfer" at once is the race. Each waits here, after its read,
    // for the other one; with the accounts locked first the other one cannot get here, and the wait just runs out.
    private sealed class Meeting
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _missing;

        public void Expect(int handlers) => _missing = handlers;

        public async Task ArriveAsync()
        {
            if (_missing <= 0) return;
            if (Interlocked.Decrement(ref _missing) == 0) _all.TrySetResult();
            await Task.WhenAny(_all.Task, Task.Delay(TimeSpan.FromMilliseconds(200)));
        }
    }

    private sealed class TransfersThatWait(ITransferRepository transfers, Meeting meeting) : ITransferRepository
    {
        public async Task<Transfer?> GetByIdAsync(TransferId id, CancellationToken ct = default)
        {
            var found = await transfers.GetByIdAsync(id, ct);
            await meeting.ArriveAsync();
            return found;
        }

        public void Add(Transfer aggregate) => transfers.Add(aggregate);

        public void Delete(Transfer aggregate) => transfers.Delete(aggregate);

        public Task LockAsync(IEnumerable<TransferId> ids, CancellationToken ct = default) => transfers.LockAsync(ids, ct);
    }
}
