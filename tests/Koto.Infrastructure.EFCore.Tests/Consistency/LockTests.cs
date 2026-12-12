using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

public sealed record TransferMoney(AccountId From, AccountId To, int Amount, bool Lock) : ICommand;

/// <summary>Counts how many times the handler ran: a repeat after a lost race runs it again.</summary>
public sealed class HandlerRuns
{
    private int _count;
    private int _longWaits;

    public int Count => _count;

    /// <summary>Attempts that the lock ended after two seconds of waiting: the lock's own answer, the command is repeated.</summary>
    public int LongWaits => _longWaits;

    public void Add() => Interlocked.Increment(ref _count);

    public void AddLongWait() => Interlocked.Increment(ref _longWaits);
}

public sealed class TransferMoneyHandler(IRepository<Account, AccountId> accounts, HandlerRuns runs) : ICommandHandler<TransferMoney>
{
    public async Task<AppResult> HandleAsync(TransferMoney command, CancellationToken ct = default)
    {
        runs.Add();
        if (command.Lock)
        {
            try
            {
                await accounts.LockAsync([command.From, command.To], ct);
            }
            catch (DbException e) when (e.SqlState == "55P03")
            {
                runs.AddLongWait();
                throw;
            }
        }

        var from = await accounts.GetByIdAsync(command.From, ct);
        if (from is null)
            return new AccountNotFound(command.From.Value);
        var to = await accounts.GetByIdAsync(command.To, ct);
        if (to is null)
            return new AccountNotFound(command.To.Value);

        var withdrawn = from.Withdraw(command.Amount);
        if (withdrawn.IsFailure)
            return withdrawn;
        to.Deposit(command.Amount);
        return Result.Ok;
    }
}

/// <summary>
/// <see cref="Repository{TAgg,TId}.LockAsync"/> (B4): a command over two aggregates other commands change at the same
/// time locks their rows in the order of their ids, so crossing transfers neither conflict nor deadlock.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class LockTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private ServiceProvider Service(HandlerRuns? runs = null)
    {
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseNpgsql(postgres.ConnectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddSingleton(runs ?? new HandlerRuns());
        services.AddTransient<ICommandHandler<TransferMoney>, TransferMoneyHandler>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private BankDb NewDb() => new(new DbContextOptionsBuilder<BankDb>().UseNpgsql(postgres.ConnectionString).Options);

    private async Task<AccountId[]> OpenAccounts(int count, int balance)
    {
        var ids = Enumerable.Range(0, count).Select(_ => AccountId.New()).ToArray();
        await using var db = NewDb();
        foreach (var id in ids)
            db.Accounts.Add(new Account(id, balance));
        await db.SaveChangesAsync();
        return ids;
    }

    private static List<TransferMoney> CrossingTransfers(AccountId[] accounts, int count, bool @lock)
    {
        var random = new Random(7);
        return [.. Enumerable.Range(0, count).Select(_ =>
        {
            var from = random.Next(accounts.Length);
            var to = (from + 1 + random.Next(accounts.Length - 1)) % accounts.Length;
            return new TransferMoney(accounts[from], accounts[to], 1, @lock);
        })];
    }

    private static async Task<List<AppResult>> SendAll(ServiceProvider service, IEnumerable<TransferMoney> commands, int parallel)
    {
        var results = new ConcurrentBag<AppResult>();
        await Parallel.ForEachAsync(commands, new ParallelOptions { MaxDegreeOfParallelism = parallel }, async (command, _) =>
        {
            await using var scope = service.CreateAsyncScope();
            results.Add(await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command));
        });
        return [.. results];
    }

    [Fact]
    public async Task Two_thousand_crossing_transfers_that_lock_their_accounts_never_conflict()
    {
        var accounts = await OpenAccounts(4, balance: 1_000_000);
        var runs = new HandlerRuns();
        await using var service = Service(runs);

        // Four accounts let two transfers run at once: eight in flight keep every account contended, and the queue
        // stays short enough for a slow machine.
        var results = await SendAll(service, CrossingTransfers(accounts, 2000, @lock: true), parallel: 8);

        results.Should().OnlyContain(r => r.IsSuccess);
        // One run per transfer: not a single write conflict and not a single deadlock, so no repeat of that kind. The
        // only repeat allowed is the lock's own: on a slow machine an attempt may wait its two seconds out (55P03).
        // A wrong order of the locks is not mistaken for a slow machine while PostgreSQL's deadlock_timeout (1 s by
        // default) is shorter than the lock's two seconds: the deadlock answers 40P01 first.
        runs.Count.Should().Be(2000 + runs.LongWaits);
        runs.LongWaits.Should().BeLessThan(200, "a slow machine ends a few waits, not every tenth");
        await using var db = NewDb();
        (await db.Accounts.Where(a => accounts.Contains(a.Id)).SumAsync(a => a.Balance)).Should().Be(4_000_000);
    }

    [Fact]
    public async Task Without_the_lock_the_same_transfers_lose_races()
    {
        // The control: the same load without LockAsync repeats commands (and may give up).
        var accounts = await OpenAccounts(4, balance: 1_000_000);
        var runs = new HandlerRuns();
        await using var service = Service(runs);

        _ = await SendAll(service, CrossingTransfers(accounts, 300, @lock: false), parallel: 32);

        runs.Count.Should().BeGreaterThan(300);
    }

    private async Task<bool> WaitingForARowLockAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT count(*) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid WHERE NOT l.granted AND a.datname = current_database()",
            connection);
        return (long)(await command.ExecuteScalarAsync())! > 0;
    }

    [Fact]
    public async Task A_lock_waits_for_the_command_that_holds_the_row()
    {
        var accounts = await OpenAccounts(1, balance: 10);
        await using var service = Service();
        await using var first = service.CreateAsyncScope();
        var firstUow = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await firstUow.BeginTransactionAsync();
        await first.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().LockAsync(accounts);

        await using var second = service.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var waiting = second.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().LockAsync(accounts);
        // Postgres itself says the second transaction waits for the row lock: a fact, where a pause only hoped so.
        await Koto.Testing.Integration.Eventually.AssertAsync(
            WaitingForARowLockAsync, TimeSpan.FromSeconds(10), "the second lock waits in Postgres", TimeSpan.FromMilliseconds(20));
        waiting.IsCompleted.Should().BeFalse();

        await firstUow.RollbackAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_lock_waits_at_most_two_seconds_then_the_attempt_loses_the_race()
    {
        var accounts = await OpenAccounts(1, balance: 10);
        await using var service = Service();
        await using var first = service.CreateAsyncScope();
        var firstUow = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await firstUow.BeginTransactionAsync();
        await first.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().LockAsync(accounts);

        await using var second = service.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var watch = Stopwatch.StartNew();
        var act = () => second.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().LockAsync(accounts);

        var thrown = await act.Should().ThrowAsync<Exception>();
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.8)).And.BeLessThan(TimeSpan.FromSeconds(4));
        thrown.Which.Should().BeAssignableTo<DbException>().Which.SqlState.Should().Be("55P03");
        await firstUow.RollbackAsync();
    }

    // PostgreSQL's lock_timeout bounds each wait, and a lock over two rows that two commands hold waits twice: for the
    // first row, then for the second. Each wait here is shorter than two seconds, the two together are longer.
    [Fact]
    public async Task A_lock_behind_two_holders_in_turn_waits_two_seconds_in_all()
    {
        // The rows are locked in the order of their ids, and PostgreSQL orders uuids as their text.
        var accounts = (await OpenAccounts(2, balance: 10)).OrderBy(a => a.Value.ToString(), StringComparer.Ordinal).ToArray();
        await using var service = Service();
        await using var first = service.CreateAsyncScope();
        var firstUow = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await firstUow.BeginTransactionAsync();
        await Accounts(first).LockAsync([accounts[0]]);
        await using var second = service.CreateAsyncScope();
        var secondUow = second.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await secondUow.BeginTransactionAsync();
        await Accounts(second).LockAsync([accounts[1]]);

        await using var third = service.CreateAsyncScope();
        await third.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var watch = Stopwatch.StartNew();
        var thirdLock = Accounts(third).LockAsync(accounts);
        var holdersLetGo = LetGoInTurnAsync(watch, firstUow, secondUow);

        var act = () => thirdLock;
        (await act.Should().ThrowAsync<DbException>()).Which.SqlState.Should().Be("55P03");
        await holdersLetGo;
    }

    // The first row is free after 1.3 s, the second 1.7 s later: three seconds in all, neither wait reaches two.
    private static async Task LetGoInTurnAsync(Stopwatch watch, IUnitOfWork first, IUnitOfWork second)
    {
        if (TimeSpan.FromSeconds(1.3) - watch.Elapsed is { } left && left > TimeSpan.Zero)
            await Task.Delay(left);
        await first.RollbackAsync();
        await Task.Delay(TimeSpan.FromSeconds(1.7));
        await second.RollbackAsync();
    }

    // The lock that waited its two seconds is a lost race like any other: the attempt is rolled back, and the command
    // runs again in a new transaction and locks again.
    [Fact]
    public async Task A_command_whose_lock_waited_two_seconds_is_repeated_and_succeeds()
    {
        var accounts = await OpenAccounts(2, balance: 10);
        var runs = new HandlerRuns();
        await using var service = Service(runs);
        await using var holder = service.CreateAsyncScope();
        var holderUow = holder.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await holderUow.BeginTransactionAsync();
        await Accounts(holder).LockAsync([accounts[0]]);

        await using var scope = service.CreateAsyncScope();
        var sending = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new TransferMoney(accounts[0], accounts[1], 1, Lock: true));
        // The holder lets go once the command has started its second attempt.
        await Koto.Testing.Integration.Eventually.AssertAsync(
            () => Task.FromResult(runs.Count == 2), TimeSpan.FromSeconds(10), "the command runs a second time", TimeSpan.FromMilliseconds(20));
        await holderUow.RollbackAsync();

        (await sending).IsSuccess.Should().BeTrue();
        runs.Count.Should().Be(2);
        runs.LongWaits.Should().Be(1);
    }

    // Only the lock's own two seconds are a lost race. A statement that PostgreSQL cancelled earlier (an administrator's
    // pg_cancel_backend) fails as it is.
    [Fact]
    public async Task A_lock_cancelled_before_its_two_seconds_is_not_a_lost_race()
    {
        var accounts = await OpenAccounts(1, balance: 10);
        await using var service = Service();
        await using var first = service.CreateAsyncScope();
        var firstUow = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await firstUow.BeginTransactionAsync();
        await Accounts(first).LockAsync(accounts);
        await using var second = service.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var waiting = Accounts(second).LockAsync(accounts);
        await Koto.Testing.Integration.Eventually.AssertAsync(
            WaitingForARowLockAsync, TimeSpan.FromSeconds(10), "the second lock waits in Postgres", TimeSpan.FromMilliseconds(20));

        await CancelTheWaitingStatementAsync();

        var act = () => waiting;
        (await act.Should().ThrowAsync<DbException>()).Which.SqlState.Should().Be("57014");
        await firstUow.RollbackAsync();
    }

    [Fact]
    public async Task A_caller_that_cancels_the_wait_gets_its_cancellation()
    {
        var accounts = await OpenAccounts(1, balance: 10);
        await using var service = Service();
        await using var first = service.CreateAsyncScope();
        var firstUow = first.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await firstUow.BeginTransactionAsync();
        await Accounts(first).LockAsync(accounts);
        await using var second = service.CreateAsyncScope();
        await second.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        using var cancellation = new CancellationTokenSource();
        var waiting = Accounts(second).LockAsync(accounts, cancellation.Token);
        await Koto.Testing.Integration.Eventually.AssertAsync(
            WaitingForARowLockAsync, TimeSpan.FromSeconds(10), "the second lock waits in Postgres", TimeSpan.FromMilliseconds(20));

        await cancellation.CancelAsync();

        var act = () => waiting;
        await act.Should().ThrowAsync<OperationCanceledException>();
        await firstUow.RollbackAsync();
    }

    private async Task CancelTheWaitingStatementAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT pg_cancel_backend(l.pid) FROM pg_locks l JOIN pg_stat_activity a ON a.pid = l.pid WHERE NOT l.granted AND a.datname = current_database()",
            connection);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task The_two_seconds_bound_the_lock_and_not_the_statements_after_it()
    {
        var accounts = await OpenAccounts(1, balance: 10);
        await using var service = Service();
        await using var scope = service.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await uow.BeginTransactionAsync();
        var db = scope.ServiceProvider.GetRequiredService<BankDb>();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '7s'");

        await Accounts(scope).LockAsync(accounts);

        (await ShowAsync(db, "statement_timeout")).Should().Be("7s", "the lock puts back what the transaction had");
        (await ShowAsync(db, "lock_timeout")).Should().Be("2s", "a later wait for a row still ends after two seconds");
        await uow.RollbackAsync();
    }

    private static IRepository<Account, AccountId> Accounts(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>();

    private static Task<string> ShowAsync(BankDb db, string setting) =>
        db.Database.SqlQuery<string>($"""SELECT current_setting({setting}) AS "Value" """).SingleAsync();

    [Fact]
    public async Task A_lock_outside_the_transaction_of_a_command_is_refused()
    {
        var accounts = await OpenAccounts(2, balance: 10);
        await using var service = Service();
        await using var scope = service.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().LockAsync(accounts);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*outside the transaction of a command*");
    }

    [Fact]
    public async Task A_lock_over_an_aggregate_already_read_in_the_transaction_is_refused()
    {
        var accounts = await OpenAccounts(2, balance: 10);
        await using var service = Service();
        await using var scope = service.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>();
        _ = await repository.GetByIdAsync(accounts[1]);

        var act = () => repository.LockAsync(accounts);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*Account {accounts[1]}*already read*");
    }

    [Fact]
    public async Task A_second_lock_in_the_same_transaction_is_refused()
    {
        var accounts = await OpenAccounts(2, balance: 10);
        await using var service = Service();
        await using var scope = service.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>();
        await repository.LockAsync([accounts[0]]);

        var act = () => repository.LockAsync([accounts[1]]);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*second time*one call*");
    }

    [Fact]
    public async Task The_repeat_of_a_command_locks_again_in_its_own_transaction()
    {
        // A rollback ends the transaction: the next attempt is a new transaction and may lock again.
        var accounts = await OpenAccounts(2, balance: 10);
        await using var service = Service();
        await using var scope = service.CreateAsyncScope();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>();
        await uow.BeginTransactionAsync();
        await repository.LockAsync(accounts);
        _ = await repository.GetByIdAsync(accounts[0]);
        await uow.RollbackAsync();

        await uow.BeginTransactionAsync();
        await repository.LockAsync(accounts);
        await uow.RollbackAsync();
    }

    [Fact]
    public async Task A_database_other_than_postgres_cannot_lock()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BankDb>().Database.EnsureCreatedAsync();
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginTransactionAsync();

        var act = () => scope.ServiceProvider.GetRequiredService<IRepository<Account, AccountId>>().LockAsync([AccountId.New()]);

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("*PostgreSQL*Sqlite*");
    }

    [Fact]
    public async Task A_hand_written_repository_says_it_cannot_lock()
    {
        IRepository<Account, AccountId> repository = new HandWrittenAccounts();

        var act = () => repository.LockAsync([AccountId.New()]);

        (await act.Should().ThrowAsync<NotSupportedException>()).WithMessage("HandWrittenAccounts does not implement LockAsync*");
    }

    private sealed class HandWrittenAccounts : IRepository<Account, AccountId>
    {
        public Task<Account?> GetByIdAsync(AccountId id, CancellationToken ct = default) => Task.FromResult<Account?>(null);

        public void Add(Account aggregate) { }

        public void Delete(Account aggregate) { }
    }
}
