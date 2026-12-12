using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Koto.Tests.Shared;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record PayLocked(TillId From, TillId To, JournalId Journal, int Coins) : ICommand;

// Other tests scan this assembly for handlers: no dependency beyond the repository.
public sealed class PayLockedHandler(IEventSourcedRepository<Till, TillId> tills) : ICommandHandler<PayLocked>
{
    public static readonly LockedRuns Runs = new();

    /// <summary>Attempts that waited for a lock longer than two seconds: the lock's own answer, the command is repeated.</summary>
    public static readonly LockedRuns LongWaits = new();

    public async Task<AppResult> HandleAsync(PayLocked command, CancellationToken ct = default)
    {
        Runs.Add();
        try
        {
            await tills.LockAsync([command.From, command.To], ct);
        }
        catch (DbException e) when (e.SqlState == "55P03")
        {
            LongWaits.Add();
            throw;
        }

        if (await tills.GetByIdAsync(command.From, ct) is not { } payer)
            return new TillNotFound(command.From.Value);
        payer.Pay(command.To, command.Journal, command.Coins);
        tills.Append(payer);
        return AppResult.Ok;
    }
}

/// <summary>Counts how many times the handler ran: a repeat after a lost race runs it again.</summary>
public sealed class LockedRuns
{
    private int _count;

    public int Count => _count;

    public void Add() => Interlocked.Increment(ref _count);
}

/// <summary>
/// <see cref="MartenEventSourcedRepository{TAgg,TId}.LockAsync"/> (B4): crossing payments between event-sourced tills
/// lock both streams in the order of their ids and never lose a race.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class LockTests : IAsyncLifetime
{
    private string _connectionString = "";
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestPostgres.CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKotoMartenWithoutOutbox(_connectionString);
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<PayLocked>, PayLockedHandler>();
        services.AddTransient<IDomainEventHandler<TillPaid>, CreditThePayee>();
        services.AddTransient<IDomainEventHandler<TillGot>, WriteTheJournal>();
        _provider = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
    }

    private async Task<TillId> OpenAsync(int coins)
    {
        var till = Till.Open(coins);
        await using var scope = _provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().Append(till);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return till.Id;
    }

    private async Task<int> BalanceAsync(TillId id)
    {
        await using var scope = _provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().GetByIdAsync(id))!.Balance;
    }

    [Fact]
    public async Task Two_thousand_crossing_payments_that_lock_their_tills_never_conflict()
    {
        var tills = new List<TillId>();
        for (var i = 0; i < 6; i++)
            tills.Add(await OpenAsync(1_000_000));
        var random = new Random(3);
        var payments = Enumerable.Range(0, 2000).Select(_ =>
        {
            var from = random.Next(tills.Count);
            var to = (from + 1 + random.Next(tills.Count - 1)) % tills.Count;
            return new PayLocked(tills[from], tills[to], new JournalId(Guid.NewGuid()), 1);
        }).ToList();
        var results = new ConcurrentBag<AppResult>();
        var runsBefore = PayLockedHandler.Runs.Count;
        var longWaitsBefore = PayLockedHandler.LongWaits.Count;

        // Six tills let three payments run at once: eight in flight keep every till contended, and the queue stays
        // short enough for a slow machine.
        await Parallel.ForEachAsync(payments, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (payment, _) =>
        {
            await using var scope = _provider.CreateAsyncScope();
            results.Add(await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(payment));
        });

        results.Should().HaveCount(2000).And.OnlyContain(r => r.IsSuccess);
        // One run per payment: not a single write conflict and not a single deadlock, so no repeat of that kind. The
        // only repeat allowed is the lock's own: on a slow machine an attempt may wait longer than two seconds (55P03).
        // A wrong order of the locks is not mistaken for a slow machine while PostgreSQL's deadlock_timeout (1 s by
        // default) is shorter than the lock's two seconds: the deadlock answers 40P01 first.
        var longWaits = PayLockedHandler.LongWaits.Count - longWaitsBefore;
        (PayLockedHandler.Runs.Count - runsBefore).Should().Be(2000 + longWaits);
        longWaits.Should().BeLessThan(200, "a slow machine ends a few waits, not every tenth: GitHub's runner ended 6 of 2000 with 32 at once");
        var total = 0;
        foreach (var till in tills)
            total += await BalanceAsync(till);
        total.Should().Be(6_000_000);
    }

    [Fact]
    public async Task A_lock_waits_at_most_two_seconds_then_the_attempt_loses_the_race()
    {
        var till = await OpenAsync(10);
        await using var first = _provider.CreateAsyncScope();
        var firstUow = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await firstUow.BeginTransactionAsync();
        await first.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().LockAsync([till]);

        await using var second = _provider.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var act = () => second.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().LockAsync([till]);

        (await act.Should().ThrowAsync<DbException>()).Which.SqlState.Should().Be("55P03");
        await firstUow.RollbackAsync();
    }

    [Fact]
    public async Task A_lock_outside_the_transaction_of_a_command_is_refused()
    {
        var till = await OpenAsync(10);
        await using var scope = _provider.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>().LockAsync([till]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*outside the transaction of a command*");
    }

    [Fact]
    public async Task A_lock_over_an_aggregate_already_read_in_the_transaction_is_refused()
    {
        var a = await OpenAsync(10);
        var b = await OpenAsync(10);
        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var tills = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>();
        _ = await tills.GetByIdAsync(b);

        var act = () => tills.LockAsync([a, b]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*Till {b}*already read*");
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().RollbackAsync();
    }

    [Fact]
    public async Task A_second_lock_in_the_same_transaction_is_refused_and_the_repeat_locks_again()
    {
        var a = await OpenAsync(10);
        var b = await OpenAsync(10);
        await using var scope = _provider.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var tills = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Till, TillId>>();
        await uow.BeginTransactionAsync();
        await tills.LockAsync([a]);

        var act = () => tills.LockAsync([b]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*second time*one call*");
        _ = await tills.GetByIdAsync(a);
        await uow.RollbackAsync();
        await uow.BeginTransactionAsync();
        await tills.LockAsync([a, b]);
        await uow.RollbackAsync();
    }
}
