using System.Collections.Concurrent;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Koto.Application;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres;
using Koto.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;
using Wolverine.Tracking;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record PayoutRequested : IntegrationEvent
{
    public Guid AccountId { get; init; }

    public int Coins { get; init; }
}

public sealed record Payout(AccountId Account, int Coins) : ICommand;

/// <summary>Pays out; its first run for an account fails, as a timeout of the database would.</summary>
public sealed class PayoutHandler(IEventSourcedRepository<Account, AccountId> accounts) : ICommandHandler<Payout>
{
    public static readonly ConcurrentDictionary<Guid, int> Runs = new();

    public async Task<AppResult> HandleAsync(Payout command, CancellationToken ct = default)
    {
        var run = Runs.AddOrUpdate(command.Account.Value, 1, (_, n) => n + 1);
        var account = (await accounts.GetByIdAsync(command.Account, ct))!;
        account.Move(-command.Coins);
        accounts.Append(account);
        if (run == 1)
            throw new TimeoutException("The payout fails once.");
        return AppResult.Ok;
    }
}

public sealed class PayoutRequestedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<PayoutRequested>> logger)
    : IntegrationEventConsumerBase<PayoutRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(PayoutRequested requested, CancellationToken ct) =>
        new(new Payout(new AccountId(requested.AccountId), requested.Coins));
}

/// <summary>
/// A behavior of the service, registered before <c>AddTransactionBehavior()</c>: the first time it sees a payout it
/// opens an audit account in a scope of its own and commits it, so the record would survive a rollback of the command.
/// </summary>
public sealed class AuditPayouts<TRequest, TResponse>(IServiceScopeFactory scopes) : IPipelineBehavior<TRequest, TResponse>
{
    /// <summary>The audit account of each audited payout, by the account paid out.</summary>
    public static readonly ConcurrentDictionary<Guid, Guid> Audited = new();

    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        var auditId = Guid.NewGuid();
        if (request is Payout payout && Audited.TryAdd(payout.Account.Value, auditId))
        {
            await using var audit = scopes.CreateAsyncScope();
            audit.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(Account.Open(auditId));
            await audit.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
        }

        return await next();
    }
}

/// <summary>
/// review5-runtime 1 (owner's finding 1 of round 5) on Marten: the mark "consumed" goes only into the transaction of an
/// attempt of the consumer's command. A behavior of the service that commits in a scope of its own before
/// <c>TransactionBehavior</c> used to carry the mark away; when the command then failed, the retry was skipped and the
/// work lost. Now that commit throws.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class SideCommitInTheConsumersFlowTests : IAsyncLifetime
{
    private sealed class Problems : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Problems owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    owner.Entries.Enqueue(formatter(state, exception) + " " + exception?.Message);
            }
        }
    }

    private readonly Problems _problems = new();
    private string _connectionString = "";
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestPostgres.CreateDatabaseAsync();
        var connection = _connectionString;
        _host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Development) // a test host owns its schema
            .ConfigureLogging(logging => logging.AddProvider(_problems))
            .UseWolverine(opts =>
            {
                opts.UseKotoInProcessMessaging(typeof(PayoutRequestedConsumer).Assembly);
                opts.PollOften();
            })
            .ConfigureServices(services =>
            {
                services.AddKotoMarten(connection);
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(connection);
                services.AddKotoApplication(
                    o => o.AddLoggingBehavior().AddBehavior(typeof(AuditPayouts<,>)).AddTransactionBehavior(),
                    typeof(PayoutRequestedConsumer).Assembly);
            })
            .StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    // The probe new5/N5 BehaviorProbes on Marten: AddLoggingBehavior().AddBehavior(audit).AddTransactionBehavior(), the
    // audit commits in a scope of its own, the consumer's command fails once.
    [Fact]
    public async Task A_behavior_that_commits_before_the_commands_transaction_throws_and_the_retry_does_the_work()
    {
        var account = Account.Open();
        account.Move(10);
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        var requested = new PayoutRequested { AccountId = account.Id.Value, Coins = 4, OccurredAt = DateTimeOffset.UnixEpoch };
        await _host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(requested).AsTask()));

        using var all = new AssertionScope();
        // The side commit threw, and the text says what happened and what to do.
        _problems.Entries.Should().Contain(e =>
            e.Contains($"a unit of work in this flow committed while {typeof(PayoutRequestedConsumer).FullName} was sending its command", StringComparison.Ordinal)
            && e.Contains("One unit of work per message", StringComparison.Ordinal));
        // It wrote nothing: neither its stream nor the mark "consumed".
        await using var reading = _host.Services.CreateAsyncScope();
        var accounts = reading.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        (await accounts.GetByIdAsync(new AccountId(AuditPayouts<Payout, AppResult>.Audited[account.Id.Value]))).Should().BeNull();
        // So the event was not skipped: the retries ran the command, which failed once and then did the work.
        PayoutHandler.Runs.GetValueOrDefault(account.Id.Value).Should().Be(2);
        (await accounts.GetByIdAsync(account.Id))!.Balance.Should().Be(6);
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
    }

    private async Task<bool> ConsumedAsync(Guid eventId)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM koto.consumed_messages WHERE consumer = $1 AND message_id = $2 AND completed_at IS NOT NULL",
            connection);
        command.Parameters.AddWithValue(typeof(PayoutRequestedConsumer).FullName!);
        command.Parameters.AddWithValue(eventId);
        return (long)(await command.ExecuteScalarAsync())! == 1;
    }
}
