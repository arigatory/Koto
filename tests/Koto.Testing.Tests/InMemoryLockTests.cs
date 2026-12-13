using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// <see cref="InMemoryRepository{TAgg,TId}.LockAsync"/> locks for real (B4): a concurrent test on the double shows the
/// same outcome as on the database — crossing transfers that lock never conflict, a lock waits for its holder, a wait
/// of two seconds in all loses the race, and a writer waits for the lock as an UPDATE waits for a locked row.
/// </summary>
public sealed class InMemoryLockTests
{
    private sealed record PurseId(Guid Value) : StronglyTypedId<Guid>(Value)
    {
        public static PurseId New() => new(Guid.NewGuid());
    }

    private sealed record PurseIsEmpty(int Coins) : Error("purses.purse.is-empty", "Not enough coins.");

    private sealed record PurseNotFound(Guid PurseId) : Error("purses.purse.not-found", "No such purse.");

    private sealed class Purse : AggregateRoot<PurseId>
    {
        private Purse(PurseId id) : base(id) { }

        public int Coins { get; private set; }

        public static Purse Open(int coins) => new(PurseId.New()) { Coins = coins };

        public Result Take(int coins)
        {
            if (coins > Coins)
                return new PurseIsEmpty(Coins);
            Coins -= coins;
            return Result.Ok;
        }

        public void Put(int coins) => Coins += coins;
    }

    private sealed class Purses(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Purse, PurseId>(unitOfWork);

    private sealed record Move(PurseId From, PurseId To, bool Lock) : ICommand;

    private sealed class Runs
    {
        private int _count;

        public int Count => _count;

        public void Add() => Interlocked.Increment(ref _count);
    }

    private sealed class MoveHandler(IRepository<Purse, PurseId> purses, Runs runs) : ICommandHandler<Move>
    {
        public async Task<AppResult> HandleAsync(Move command, CancellationToken ct = default)
        {
            runs.Add();
            if (command.Lock)
                await purses.LockAsync([command.From, command.To], ct);
            var from = await purses.GetByIdAsync(command.From, ct);
            // Other commands run here, as they would while a database answers.
            await Task.Yield();
            var to = await purses.GetByIdAsync(command.To, ct);
            if (from is null || to is null)
                return new PurseNotFound(command.From.Value);
            var taken = from.Take(1);
            if (taken.IsFailure)
                return taken;
            to.Put(1);
            await Task.Delay(1, ct);
            return Result.Ok;
        }
    }

    private static (ServiceProvider Provider, Runs Runs) Service()
    {
        var runs = new Runs();
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<IRepository<Purse, PurseId>, Purses>();
        services.AddScoped<ICommandHandler<Move>, MoveHandler>();
        services.AddSingleton(runs);
        services.AddKotoApplication(o => o.AddTransactionBehavior());
        return (services.BuildServiceProvider(), runs);
    }

    private static async Task<PurseId[]> Open(ServiceProvider provider, int count, int coins)
    {
        using var scope = provider.CreateScope();
        var purses = scope.ServiceProvider.GetRequiredService<IRepository<Purse, PurseId>>();
        var opened = Enumerable.Range(0, count).Select(_ => Purse.Open(coins)).ToList();
        opened.ForEach(purses.Add);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return [.. opened.Select(p => p.Id)];
    }

    private static async Task<List<AppResult>> Moves(ServiceProvider provider, PurseId[] purses, int count, bool @lock)
    {
        var random = new Random(11);
        var moves = Enumerable.Range(0, count).Select(_ =>
        {
            var from = random.Next(purses.Length);
            return new Move(purses[from], purses[(from + 1 + random.Next(purses.Length - 1)) % purses.Length], @lock);
        }).ToList();
        var results = new ConcurrentBag<AppResult>();
        await Parallel.ForEachAsync(moves, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (move, _) =>
        {
            await using var scope = provider.CreateAsyncScope();
            results.Add(await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(move));
        });
        return [.. results];
    }

    private static async Task<int> Total(ServiceProvider provider, PurseId[] ids)
    {
        using var scope = provider.CreateScope();
        var purses = scope.ServiceProvider.GetRequiredService<IRepository<Purse, PurseId>>();
        var total = 0;
        foreach (var id in ids)
            total += (await purses.GetByIdAsync(id))!.Coins;
        return total;
    }

    [Fact]
    public async Task Two_thousand_crossing_moves_that_lock_their_purses_never_conflict()
    {
        var (provider, runs) = Service();
        await using var _ = provider;
        var purses = await Open(provider, 4, coins: 1_000_000);

        var results = await Moves(provider, purses, 2000, @lock: true);

        results.Should().HaveCount(2000).And.OnlyContain(r => r.IsSuccess);
        runs.Count.Should().Be(2000);
        (await Total(provider, purses)).Should().Be(4_000_000);
    }

    [Fact]
    public async Task Without_the_lock_the_same_moves_lose_races_as_on_the_database()
    {
        var (provider, runs) = Service();
        await using var _ = provider;
        var purses = await Open(provider, 4, coins: 1_000_000);

        var results = await Moves(provider, purses, 300, @lock: false);

        runs.Count.Should().BeGreaterThan(300);
        (await Total(provider, purses)).Should().Be(4_000_000);
        results.Should().OnlyContain(r => r.IsSuccess || r.FirstError.Code == "general.aggregate.conflict");
    }

    private static async Task<(InMemoryStore Store, PurseId Id)> OnePurse()
    {
        var unitOfWork = new InMemoryUnitOfWork();
        var purse = Purse.Open(10);
        new Purses(unitOfWork).Add(purse);
        await unitOfWork.CommitAsync();
        return (unitOfWork.Store, purse.Id);
    }

    [Fact]
    public async Task A_lock_waits_for_the_unit_of_work_that_holds_it()
    {
        var (store, id) = await OnePurse();
        var first = new InMemoryUnitOfWork(store);
        await first.BeginTransactionAsync();
        await new Purses(first).LockAsync([id]);

        var second = new InMemoryUnitOfWork(store);
        await second.BeginTransactionAsync();
        var waiting = new Purses(second).LockAsync([id]);
        await Task.Delay(100);
        waiting.IsCompleted.Should().BeFalse();

        await first.CommitAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        await second.RollbackAsync();
    }

    [Fact]
    public async Task A_lock_waits_at_most_two_seconds_then_the_attempt_loses_the_race()
    {
        var (store, id) = await OnePurse();
        var first = new InMemoryUnitOfWork(store);
        await first.BeginTransactionAsync();
        await new Purses(first).LockAsync([id]);
        var second = new InMemoryUnitOfWork(store);
        await second.BeginTransactionAsync();
        var watch = Stopwatch.StartNew();

        var act = () => new Purses(second).LockAsync([id]);

        await act.Should().ThrowAsync<DBConcurrencyException>();
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.9));
        await first.RollbackAsync();
    }

    // As on the database: two seconds for the whole lock, not for each aggregate.
    [Fact]
    public async Task A_lock_behind_two_holders_in_turn_waits_two_seconds_in_all()
    {
        var store = new InMemoryStore();
        var setup = new InMemoryUnitOfWork(store);
        Purse[] purses = [Purse.Open(10), Purse.Open(10)];
        foreach (var purse in purses)
            new Purses(setup).Add(purse);
        await setup.CommitAsync();
        // The purses are locked in the order of their ids.
        var ids = purses.Select(p => p.Id).OrderBy(id => id.ToString(), StringComparer.Ordinal).ToArray();
        var first = new InMemoryUnitOfWork(store);
        await first.BeginTransactionAsync();
        await new Purses(first).LockAsync([ids[0]]);
        var second = new InMemoryUnitOfWork(store);
        await second.BeginTransactionAsync();
        await new Purses(second).LockAsync([ids[1]]);

        var third = new InMemoryUnitOfWork(store);
        await third.BeginTransactionAsync();
        var thirdLock = new Purses(third).LockAsync(ids);
        // The first purse is free after 1.3 s, the second 1.7 s later: neither wait reaches two seconds.
        await Task.Delay(TimeSpan.FromSeconds(1.3));
        await first.RollbackAsync();
        var secondLetsGo = Task.Delay(TimeSpan.FromSeconds(1.7)).ContinueWith(_ => second.RollbackAsync()).Unwrap();

        var act = () => thirdLock;
        await act.Should().ThrowAsync<DBConcurrencyException>();
        await secondLetsGo;
    }

    [Fact]
    public async Task A_writer_that_did_not_lock_waits_for_the_lock_and_then_conflicts_as_an_update_does()
    {
        var (store, id) = await OnePurse();
        var writer = new InMemoryUnitOfWork(store);
        await writer.BeginTransactionAsync();
        (await new Purses(writer).GetByIdAsync(id))!.Put(1);
        var holder = new InMemoryUnitOfWork(store);
        await holder.BeginTransactionAsync();
        await new Purses(holder).LockAsync([id]);
        (await new Purses(holder).GetByIdAsync(id))!.Put(5);

        var committing = writer.CommitAsync();
        await Task.Delay(100);
        committing.IsCompleted.Should().BeFalse("an UPDATE waits for the row another transaction locked");
        await holder.CommitAsync();

        await committing.Invoking(c => c).Should().ThrowAsync<DBConcurrencyException>();
        (await new Purses(new InMemoryUnitOfWork(store)).GetByIdAsync(id))!.Coins.Should().Be(15);
    }

    [Fact]
    public async Task A_lock_outside_the_transaction_of_a_command_is_refused()
    {
        var (store, id) = await OnePurse();

        var act = () => new Purses(new InMemoryUnitOfWork(store)).LockAsync([id]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*outside the transaction of a command*");
    }

    [Fact]
    public async Task A_lock_over_an_aggregate_already_read_in_the_transaction_is_refused()
    {
        var (store, id) = await OnePurse();
        var unitOfWork = new InMemoryUnitOfWork(store);
        await unitOfWork.BeginTransactionAsync();
        var purses = new Purses(unitOfWork);
        _ = await purses.GetByIdAsync(id);

        var act = () => purses.LockAsync([id]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Purse*already read*");
    }

    [Fact]
    public async Task A_second_lock_in_the_same_transaction_is_refused_and_a_rollback_releases_the_first()
    {
        var (store, id) = await OnePurse();
        var unitOfWork = new InMemoryUnitOfWork(store);
        await unitOfWork.BeginTransactionAsync();
        var purses = new Purses(unitOfWork);
        await purses.LockAsync([id]);

        var act = () => purses.LockAsync([PurseId.New()]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*second time*one call*");
        await unitOfWork.RollbackAsync();
        var other = new InMemoryUnitOfWork(store);
        await other.BeginTransactionAsync();
        await new Purses(other).LockAsync([id]).WaitAsync(TimeSpan.FromSeconds(1));
        await other.RollbackAsync();
    }

    [Fact]
    public async Task Disposing_the_scope_releases_its_locks()
    {
        var (provider, _) = Service();
        await using var __ = provider;
        var ids = await Open(provider, 1, coins: 1);
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
            await scope.ServiceProvider.GetRequiredService<IRepository<Purse, PurseId>>().LockAsync(ids);
        }

        await using var next = provider.CreateAsyncScope();
        await next.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        await next.ServiceProvider.GetRequiredService<IRepository<Purse, PurseId>>().LockAsync(ids).WaitAsync(TimeSpan.FromSeconds(1));
    }
}
