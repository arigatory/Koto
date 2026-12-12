using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

/// <summary>
/// probe4-transfer Н3, the owner's decision 6: a statement that lost a race for a row (a deadlock, a serialization
/// failure, a lock timeout) is an ordinary event under load that <c>TransactionBehavior</c> repeats or answers with 409.
/// So is a lost race for a key (a unique violation, <c>23505</c>): a client's repeat of a creation (fifth review).
/// EF Core logs it at <c>Debug</c> without a stack trace, as the README promises; any other database error stays an error.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class LostRaceLoggingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private sealed record Entry(string Category, LogLevel Level, EventId Id, Exception? Exception);

    private sealed class Capture : ILoggerProvider
    {
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);

        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<Entry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new Entry(category, logLevel, eventId, exception));
        }
    }

    private ServiceProvider Service(Capture capture, string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture).SetMinimumLevel(LogLevel.Debug));
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseNpgsql(connectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts: 1); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<WithdrawMoney>, WithdrawMoneyHandler>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private BankDb NewDb() => new(new DbContextOptionsBuilder<BankDb>().UseNpgsql(postgres.ConnectionString).Options);

    private static IEnumerable<Entry> FromEfCore(Capture capture) =>
        capture.Entries.Where(e => e.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));

    [Fact]
    public async Task A_lock_timeout_is_logged_by_EF_Core_at_Debug_without_the_exception()
    {
        var id = AccountId.New();
        await using (var setup = NewDb())
        {
            setup.Accounts.Add(new Account(id, 10));
            await setup.SaveChangesAsync();
        }

        // Another command holds the row; this one gives up waiting after 100 ms (SQLSTATE 55P03).
        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Accounts" WHERE "Id" = {id.Value} FOR UPDATE""");
        var capture = new Capture();
        await using var service = Service(capture, postgres.ConnectionString + ";Options=-c lock_timeout=100");

        await using (var scope = service.CreateAsyncScope())
        {
            // A lock timeout is a lost race (B6): the command answers 409 instead of throwing.
            var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new WithdrawMoney(id, 3));
            result.FirstError.Code.Should().Be("general.aggregate.conflict");
        }

        var efCore = FromEfCore(capture).ToList();
        efCore.Should().NotContain(e => e.Level >= LogLevel.Error);
        efCore.Should().Contain(e => e.Id.Id == 20102 && e.Level == LogLevel.Debug && e.Exception == null,
            "the failed command is still visible at Debug");
    }

    private sealed record LockTheAccount(AccountId Id) : ICommand;

    private sealed class LockTheAccountHandler(IRepository<Account, AccountId> accounts) : ICommandHandler<LockTheAccount>
    {
        public async Task<AppResult> HandleAsync(LockTheAccount command, CancellationToken ct = default)
        {
            await accounts.LockAsync([command.Id], ct);
            return AppResult.Ok;
        }
    }

    // LockAsync bounds its statement as a whole: PostgreSQL cancels it (57014), the repository answers a lock timeout.
    [Fact]
    public async Task A_lock_that_waited_its_two_seconds_is_logged_by_EF_Core_at_Debug_without_the_exception()
    {
        var id = AccountId.New();
        await using (var setup = NewDb())
        {
            setup.Accounts.Add(new Account(id, 10));
            await setup.SaveChangesAsync();
        }

        // Another command holds the row for longer than the lock waits.
        await using var holder = NewDb();
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Accounts" WHERE "Id" = {id.Value} FOR UPDATE""");
        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture).SetMinimumLevel(LogLevel.Debug));
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseNpgsql(postgres.ConnectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts: 1); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<LockTheAccount>, LockTheAccountHandler>();
        await using var service = services.BuildServiceProvider(validateScopes: true);

        await using (var scope = service.CreateAsyncScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new LockTheAccount(id));
            result.FirstError.Code.Should().Be("general.aggregate.conflict");
        }

        var efCore = FromEfCore(capture).ToList();
        efCore.Should().NotContain(e => e.Level >= LogLevel.Error);
        efCore.Should().Contain(e => e.Id.Id == 20102 && e.Level == LogLevel.Debug && e.Exception == null,
            "the failed lock is still visible at Debug");
    }

    private sealed record OpenTheAccount(AccountId Id) : ICommand;

    private sealed class OpenTheAccountHandler(IRepository<Account, AccountId> accounts) : ICommandHandler<OpenTheAccount>
    {
        public Task<AppResult> HandleAsync(OpenTheAccount command, CancellationToken ct = default)
        {
            accounts.Add(new Account(command.Id, 10));
            return Task.FromResult(AppResult.Ok);
        }
    }

    [Fact]
    public async Task A_taken_key_is_logged_by_EF_Core_at_Debug_without_the_exception()
    {
        var id = AccountId.New();
        await using (var setup = NewDb())
        {
            setup.Accounts.Add(new Account(id, 10));
            await setup.SaveChangesAsync();
        }

        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture).SetMinimumLevel(LogLevel.Debug));
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseNpgsql(postgres.ConnectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<OpenTheAccount>, OpenTheAccountHandler>();
        await using var service = services.BuildServiceProvider(validateScopes: true);
        await using var scope = service.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenTheAccount(id));

        result.FirstError.Code.Should().Be("general.aggregate.already-exists");
        capture.Entries.Should().Contain(e => e.Id.Id == 1104 && e.Level == LogLevel.Warning);
        capture.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        var efCore = FromEfCore(capture).ToList();
        efCore.Should().Contain(e => e.Id.Id == 20102 && e.Level == LogLevel.Debug && e.Exception == null,
            "the failed insert is still visible at Debug");
        efCore.Should().Contain(e => e.Id.Id == 10000 && e.Level == LogLevel.Debug && e.Exception == null);
    }

    private sealed record WithdrawWhenTold(AccountId Id, int Amount) : ICommand;

    private sealed class Signals
    {
        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class WithdrawWhenToldHandler(IRepository<Account, AccountId> accounts, BankDb db, Signals signals)
        : ICommandHandler<WithdrawWhenTold>
    {
        public async Task<AppResult> HandleAsync(WithdrawWhenTold command, CancellationToken ct = default)
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION ISOLATION LEVEL REPEATABLE READ", ct);
            var account = await accounts.GetByIdAsync(command.Id, ct);
            signals.Loaded.SetResult();
            await signals.Go.Task;
            return account!.Withdraw(command.Amount);
        }
    }

    [Fact]
    public async Task A_serialization_failure_is_logged_by_EF_Core_at_Debug_and_answered_as_a_conflict()
    {
        var id = AccountId.New();
        await using (var setup = NewDb())
        {
            setup.Accounts.Add(new Account(id, 10));
            await setup.SaveChangesAsync();
        }

        // The command reads in a REPEATABLE READ snapshot; another command changes the row before it writes (40001).
        var capture = new Capture();
        var signals = new Signals();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture).SetMinimumLevel(LogLevel.Debug));
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o =>
            o.UseNpgsql(postgres.ConnectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts: 1); o.ValidateHandlers = false; });
        services.AddSingleton(signals);
        services.AddTransient<ICommandHandler<WithdrawWhenTold>, WithdrawWhenToldHandler>();
        await using var service = services.BuildServiceProvider(validateScopes: true);
        await using var scope = service.CreateAsyncScope();

        var sending = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new WithdrawWhenTold(id, 3));
        await signals.Loaded.Task;
        await using (var other = NewDb())
            await other.Database.ExecuteSqlAsync($"""UPDATE "Accounts" SET "Balance" = 9 WHERE "Id" = {id.Value}""");
        signals.Go.SetResult();
        var result = await sending;

        result.FirstError.Code.Should().Be("general.aggregate.conflict", "SQLSTATE 40001 is a lost race");
        var efCore = FromEfCore(capture).ToList();
        efCore.Should().NotContain(e => e.Level >= LogLevel.Error);
        efCore.Should().Contain(e => e.Id.Id == 20102 && e.Level == LogLevel.Debug && e.Exception == null);
    }

    [Fact]
    public async Task Any_other_database_error_is_still_an_error_with_its_exception()
    {
        var capture = new Capture();
        await using var service = Service(capture, postgres.ConnectionString);
        await using var scope = service.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BankDb>();

        var query = () => db.Database.ExecuteSqlRawAsync("SELECT * FROM no_such_table");

        await query.Should().ThrowAsync<Exception>();
        FromEfCore(capture).Should().Contain(e => e.Id.Id == 20102 && e.Level == LogLevel.Error);
    }
}
