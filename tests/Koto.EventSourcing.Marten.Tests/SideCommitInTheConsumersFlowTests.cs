using System.Collections.Concurrent;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Koto.Application;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres;
using Koto.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

/// <summary>What happens around the payout of an account, set by the test.</summary>
public static class Payouts
{
    public const string Audited = "a behavior commits an audit account before the transaction";
    public const string NotedBefore = "a wrapper of the dispatcher sends a note before the payout";
    public const string NotedAfter = "a wrapper of the dispatcher sends a note after the payout";
    public const string LosesARaceAtCommit = "the first commit of the payout loses a serialization race";

    public static readonly ConcurrentDictionary<Guid, string> Kind = new();

    /// <summary>The account of the audit or of the note, by the account paid out.</summary>
    public static readonly ConcurrentDictionary<Guid, Guid> Side = new();
}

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
        if (run == 1 && Payouts.Kind[command.Account.Value] != Payouts.LosesARaceAtCommit)
            throw new TimeoutException("The payout fails once.");
        return AppResult.Ok;
    }
}

/// <summary>A command of the service that is not the consumer's: opens the account of a note.</summary>
public sealed record NotePayout(Guid Note) : ICommand;

public sealed class NotePayoutHandler(IEventSourcedRepository<Account, AccountId> accounts) : ICommandHandler<NotePayout>
{
    public Task<AppResult> HandleAsync(NotePayout command, CancellationToken ct = default)
    {
        accounts.Append(Account.Open(command.Note));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>
/// A dispatcher of the service around Koto's: it sends a note before the payout (once per account) or after it. A
/// second command for one message: the mistake the consumer's flow refuses.
/// </summary>
public sealed class NotesAroundPayouts(ICqrsDispatcher inner) : ICqrsDispatcher
{
    public async Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default)
    {
        if (command is not Payout payout)
            return await inner.SendAsync(command, ct);

        var kind = Payouts.Kind[payout.Account.Value];
        var note = Guid.NewGuid();
        if (kind == Payouts.NotedBefore && Payouts.Side.TryAdd(payout.Account.Value, note))
            _ = await inner.SendAsync(new NotePayout(note), ct);
        var paid = await inner.SendAsync(command, ct);
        if (kind == Payouts.NotedAfter)
        {
            Payouts.Side[payout.Account.Value] = note;
            _ = await inner.SendAsync(new NotePayout(note), ct);
        }

        return paid;
    }

    public Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
        inner.SendAsync(command, ct);

    public Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
        inner.QueryAsync(query, ct);

    /// <summary>Puts this wrapper around the dispatcher <c>AddKotoApplication</c> registered.</summary>
    public static void Wrap(IServiceCollection services)
    {
        var koto = services.Single(d => d.ServiceType == typeof(ICqrsDispatcher));
        services.Remove(koto);
        services.AddScoped<ICqrsDispatcher>(sp =>
            new NotesAroundPayouts((ICqrsDispatcher)ActivatorUtilities.CreateInstance(sp, koto.ImplementationType!)));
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
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        var auditId = Guid.NewGuid();
        if (request is Payout payout
            && Payouts.Kind[payout.Account.Value] == Payouts.Audited
            && Payouts.Side.TryAdd(payout.Account.Value, auditId))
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
/// work lost. Now that commit throws, and so does the commit of a second command a wrapper of the dispatcher sends.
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

    /// <summary>Counts how the marks "consumed" were written: in a transaction of a command, or after its commit.</summary>
    private sealed class Marks(IProcessedMessageStore inner) : IProcessedMessageStore
    {
        public int InATransaction;
        public int AfterTheCommit;

        public TimeSpan ClaimTimeout => inner.ClaimTimeout;

        public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.TryClaimAsync(consumer, messageId, holder, ct);

        public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.RenewAsync(consumer, messageId, holder, ct);

        public Task<bool> TryCompleteInTransactionAsync(
            string consumer, Guid messageId, Guid holder, System.Data.Common.DbTransaction transaction, CancellationToken ct = default)
        {
            Interlocked.Increment(ref InATransaction);
            return inner.TryCompleteInTransactionAsync(consumer, messageId, holder, transaction, ct);
        }

        public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
        {
            Interlocked.Increment(ref AfterTheCommit);
            return inner.CompleteAsync(consumer, messageId, holder, ct);
        }

        public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.ReleaseAsync(consumer, messageId, holder, ct);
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
                services.Replace(ServiceDescriptor.Singleton<IProcessedMessageStore>(
                    sp => new Marks(sp.GetRequiredService<PostgresProcessedMessageStore>())));
                services.AddKotoApplication(
                    o => o.AddLoggingBehavior().AddBehavior(typeof(AuditPayouts<,>)).AddTransactionBehavior(),
                    typeof(PayoutRequestedConsumer).Assembly);
                NotesAroundPayouts.Wrap(services);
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
        var account = await OpenAccountWithTenCoinsAsync(Payouts.Audited);

        var requested = await RequestPayoutAsync(account, attemptsMayFail: true);

        using var all = new AssertionScope();
        // The side commit threw, and the text says what happened and what to do.
        _problems.Entries.Should().Contain(e =>
            e.Contains($"a unit of work in this flow committed while {typeof(PayoutRequestedConsumer).FullName} was sending its command", StringComparison.Ordinal)
            && e.Contains("One unit of work per message", StringComparison.Ordinal));
        // It wrote nothing: neither its stream nor the mark "consumed".
        await using var reading = _host.Services.CreateAsyncScope();
        var accounts = reading.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        (await accounts.GetByIdAsync(new AccountId(Payouts.Side[account.Id.Value]))).Should().BeNull();
        // So the event was not skipped: the retries ran the command, which failed once and then did the work.
        PayoutHandler.Runs.GetValueOrDefault(account.Id.Value).Should().Be(2);
        (await accounts.GetByIdAsync(account.Id))!.Balance.Should().Be(6);
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
    }

    // ── One command per message, committed once (the orchestrator's decision on a second command) ──

    // A wrapper of the dispatcher sends a command of its own before the consumer's. Before the fix its commit carried
    // the mark; the payout then failed, the retry was skipped and the coins stayed.
    [Fact]
    public async Task A_second_command_sent_before_the_consumers_command_throws_and_the_retry_does_the_work()
    {
        var account = await OpenAccountWithTenCoinsAsync(Payouts.NotedBefore);

        var requested = await RequestPayoutAsync(account, attemptsMayFail: true);

        using var all = new AssertionScope();
        _problems.Entries.Should().Contain(e =>
            e.Contains($"NotePayout committed while {typeof(PayoutRequestedConsumer).FullName} was sending its command Payout", StringComparison.Ordinal)
            && e.Contains("One command per message", StringComparison.Ordinal));
        // It wrote nothing: neither its stream nor the mark "consumed".
        await using var reading = _host.Services.CreateAsyncScope();
        var accounts = reading.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        (await accounts.GetByIdAsync(new AccountId(Payouts.Side[account.Id.Value]))).Should().BeNull();
        // So the event was not skipped: the retries ran the command, which failed once and then did the work.
        PayoutHandler.Runs.GetValueOrDefault(account.Id.Value).Should().Be(2);
        (await accounts.GetByIdAsync(account.Id))!.Balance.Should().Be(6);
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
    }

    // After the consumer's command: the payout and the mark are saved together, the second command is not saved, and
    // the message fails for everyone to see instead of committing twice.
    [Fact]
    public async Task A_second_command_sent_after_the_consumers_command_throws_and_the_payout_is_saved_once()
    {
        var account = await OpenAccountWithTenCoinsAsync(Payouts.NotedAfter);

        var requested = await RequestPayoutAsync(account, attemptsMayFail: true);

        using var all = new AssertionScope();
        _problems.Entries.Should().Contain(e =>
            e.Contains($"NotePayout committed while {typeof(PayoutRequestedConsumer).FullName} was sending its command Payout", StringComparison.Ordinal));
        await using var reading = _host.Services.CreateAsyncScope();
        var accounts = reading.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        (await accounts.GetByIdAsync(new AccountId(Payouts.Side[account.Id.Value]))).Should().BeNull();
        PayoutHandler.Runs.GetValueOrDefault(account.Id.Value).Should().Be(2, "the payout failed once, then was saved; it did not run again");
        (await accounts.GetByIdAsync(account.Id))!.Balance.Should().Be(6);
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
    }

    // ── The mark comes with the transaction of the attempt that commits (review of round 5, Б-4) ──

    // The first attempt wrote the streams and the mark and lost a serialization race at COMMIT (SQLSTATE 40001); the
    // repeat of the command wrote the mark again and committed with it. Nothing marked the event after a commit.
    [Fact]
    public async Task A_payout_that_loses_a_race_at_commit_is_repeated_and_its_mark_commits_with_the_attempt_that_wins()
    {
        var account = await OpenAccountWithTenCoinsAsync(Payouts.LosesARaceAtCommit);
        await using (var connection = new NpgsqlConnection(_connectionString))
        {
            await connection.OpenAsync();
            var schema = (string)(await new NpgsqlCommand(
                "SELECT schemaname FROM pg_tables WHERE tablename = 'mt_events'", connection).ExecuteScalarAsync())!;
            await using var trigger = new NpgsqlCommand($"""
                CREATE SEQUENCE race_once;
                CREATE FUNCTION lose_the_race() RETURNS trigger AS $$
                BEGIN
                    IF nextval('race_once') = 1 THEN
                        RAISE EXCEPTION 'could not serialize access' USING ERRCODE = '40001';
                    END IF;
                    RETURN NEW;
                END $$ LANGUAGE plpgsql;
                CREATE CONSTRAINT TRIGGER events_race AFTER INSERT ON "{schema}".mt_events DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION lose_the_race();
                """, connection);
            await trigger.ExecuteNonQueryAsync();
        }

        // No exception reaches Wolverine: the tracked session fails on one.
        var requested = await RequestPayoutAsync(account, attemptsMayFail: false);

        PayoutHandler.Runs[account.Id.Value].Should().Be(2, "the first attempt lost the race at COMMIT and the command ran again");
        await using var reading = _host.Services.CreateAsyncScope();
        var accounts = reading.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        (await accounts.GetByIdAsync(account.Id))!.Balance.Should().Be(6);
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
        var marks = (Marks)_host.Services.GetRequiredService<IProcessedMessageStore>();
        marks.InATransaction.Should().Be(2, "the attempt that lost wrote the mark, and so did the one that won");
        marks.AfterTheCommit.Should().Be(0);
    }

    private async Task<Account> OpenAccountWithTenCoinsAsync(string kind)
    {
        var account = Account.Open();
        account.Move(10);
        Payouts.Kind[account.Id.Value] = kind;
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return account;
    }

    /// <summary>Asks to pay out 4 coins and returns once Wolverine is done with the message, retries included.</summary>
    private async Task<PayoutRequested> RequestPayoutAsync(Account account, bool attemptsMayFail)
    {
        var requested = new PayoutRequested { AccountId = account.Id.Value, Coins = 4, OccurredAt = DateTimeOffset.UnixEpoch };
        var session = _host.TrackActivity().Timeout(TimeSpan.FromSeconds(30));
        if (attemptsMayFail)
            session = session.DoNotAssertOnExceptionsDetected();
        await session.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(requested).AsTask()));
        return requested;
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
