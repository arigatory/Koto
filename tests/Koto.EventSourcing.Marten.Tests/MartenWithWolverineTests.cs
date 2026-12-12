using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Koto.Tests.Shared;
using Wolverine;
using Wolverine.Tracking;

namespace Koto.EventSourcing.Marten.Tests;

public sealed record DepositRequested : IntegrationEvent
{
    public const string Topic = "wallet.deposit-requested";

    public Guid AccountId { get; init; }

    public int Coins { get; init; }
}

public sealed record Deposit(AccountId Account, int Coins) : ICommand;

/// <summary>What the consumer tests observe and the faults they inject.</summary>
public static class DepositProbe
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> Runs = new();

    /// <summary>Accounts whose first deposit loses a version race: another request appends to the stream meanwhile.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> RivalOnce = new();

    /// <summary>Accounts whose first deposit commit fails after the mark was written in its transaction.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> FailCommitOnce = new();

    /// <summary>How many times the consumer was handed the event of an account: Wolverine's attempts of the message.</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> Deliveries = new();

    public static IServiceProvider Services = null!;
    public static int FailTheNextCommit;
}

public sealed class DepositHandler(IEventSourcedRepository<Account, AccountId> accounts) : ICommandHandler<Deposit>
{
    public async Task<AppResult> HandleAsync(Deposit command, CancellationToken ct = default)
    {
        DepositProbe.Runs.AddOrUpdate(command.Account.Value, 1, (_, n) => n + 1);
        var account = (await accounts.GetByIdAsync(command.Account, ct))!;
        account.Move(command.Coins);
        accounts.Append(account);

        if (DepositProbe.RivalOnce.TryRemove(command.Account.Value, out _))
        {
            // Another request changes the account while this one runs: in a flow of its own, as a request has. A commit
            // in the command's flow is not a rival, it is a commit from the handler, and throws.
            Task rivalRequest;
            using (ExecutionContext.SuppressFlow())
            {
                rivalRequest = Task.Run(async () =>
                {
                    await using var rivalScope = DepositProbe.Services.CreateAsyncScope();
                    var rivals = rivalScope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
                    var rival = (await rivals.GetByIdAsync(command.Account, ct))!;
                    rival.Move(0);
                    rivals.Append(rival);
                    await rivalScope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
                }, ct);
            }

            await rivalRequest;
        }

        if (DepositProbe.FailCommitOnce.TryRemove(command.Account.Value, out _))
            Interlocked.Exchange(ref DepositProbe.FailTheNextCommit, 1);
        return AppResult.Ok;
    }
}

/// <summary>Breaks one commit after the mark "consumed" was written into its transaction.</summary>
public sealed class FailOnceAtCommit : ICommitParticipant
{
    public Task BeforeCommitAsync(object transaction, CancellationToken ct) =>
        Interlocked.Exchange(ref DepositProbe.FailTheNextCommit, 0) == 1
            ? Task.FromException(new InvalidOperationException("The commit failed."))
            : Task.CompletedTask;
}

/// <summary>A consumer the Koto way (ADR-042): the event becomes one command.</summary>
public sealed class DepositRequestedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<DepositRequested>> logger)
    : IntegrationEventConsumerBase<DepositRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(DepositRequested requested, CancellationToken ct)
    {
        DepositProbe.Deliveries.AddOrUpdate(requested.AccountId, 1, (_, n) => n + 1);
        return new(new Deposit(new AccountId(requested.AccountId), requested.Coins));
    }
}

public sealed record NoteDeposit(Guid AccountId);

/// <summary>Wolverine handlers that touch storage themselves: not discovered by name, included only where a test wants them.</summary>
public static class NotesWithTheSession
{
    public static void Handle(NoteDeposit note, IDocumentSession session) => session.Store(new ProcessedOperation(note.AccountId.ToString()));
}

public sealed record NoteStore(Guid AccountId);

/// <summary>review4-runtime 5: the store opens a session of its own, past the unit of work.</summary>
public static class NotesWithTheStore
{
    public static async Task Handle(NoteStore note, IDocumentStore store)
    {
        await using var session = store.LightweightSession();
        session.Store(new ProcessedOperation(note.AccountId.ToString()));
        await session.SaveChangesAsync();
    }
}

public static class NotesWithTheUnitOfWork
{
    public static Task Handle(NoteDeposit note, IUnitOfWork unitOfWork) => unitOfWork.CommitAsync();
}

public sealed record AccountAnnounced : IntegrationEvent
{
    public const string Topic = "wallet.account-announced";

    public string Label { get; init; } = "";
}

public static class AccountAnnouncedHandler
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Seen = new();

    public static int Count(string label) => Seen.GetValueOrDefault(label);

    public static void Handle(AccountAnnounced announced) => Seen.AddOrUpdate(announced.Label, 1, (_, n) => n + 1);
}

public sealed record AccountRefused(string Label) : Koto.Domain.Error("wallet.account.refused", "Refused.");

/// <summary>Opens an account, announces it to other services, then fails or succeeds as told.</summary>
public sealed record OpenAndAnnounceCommand(string Label, bool Fail) : ICommand;

public sealed class OpenAndAnnounceCommandHandler(
    IEventSourcedRepository<Account, AccountId> accounts, IIntegrationEventPublisher publisher)
    : ICommandHandler<OpenAndAnnounceCommand>
{
    public async Task<AppResult> HandleAsync(OpenAndAnnounceCommand command, CancellationToken ct = default)
    {
        accounts.Append(Account.Open());
        await publisher.PublishAsync(new AccountAnnounced { Label = command.Label, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        if (command.Fail)
            return new AccountRefused(command.Label);
        return Koto.Domain.Result.Ok;
    }
}

/// <summary>Opens an account and publishes an event of a contracts assembly nobody routed.</summary>
public sealed record OpenAndIssueReceiptCommand(Guid AccountId) : ICommand;

public sealed class OpenAndIssueReceiptCommandHandler(
    IEventSourcedRepository<Account, AccountId> accounts, IIntegrationEventPublisher publisher)
    : ICommandHandler<OpenAndIssueReceiptCommand>
{
    public async Task<AppResult> HandleAsync(OpenAndIssueReceiptCommand command, CancellationToken ct = default)
    {
        accounts.Append(Account.Open(command.AccountId));
        await publisher.PublishAsync(new ForgottenContracts.ReceiptIssuedV1 { OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        return Koto.Domain.Result.Ok;
    }
}

/// <summary>
/// A Marten service with Wolverine. Marten and the Wolverine outbox share Weasel, their database library (Koto
/// 0.5.0-preview.4 failed at start with Weasel 9 next to Weasel 8). One road (ADR-042, review3-runtime blockers 1 and
/// 2): a consumer sends a command, the mark "consumed" commits in the command's transaction, and a Wolverine handler
/// that touches storage stops the start.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class MartenWithWolverineTests : IAsyncLifetime
{
    private string _connectionString = "";

    private IHost _host = null!;

    private Task<IHost> StartAsync(Action<WolverineOptions>? extra = null)
    {
        var connection = _connectionString;
        return Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Development) // a test host owns its schema, as WebApplicationFactory does
            .UseWolverine(opts =>
            {
                opts.UseKotoInProcessMessaging(typeof(DepositRequestedConsumer).Assembly);
                opts.PollOften();
                extra?.Invoke(opts);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoMarten(connection);
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(connection);
                services.AddSingleton<ICommitParticipant, FailOnceAtCommit>();
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(DepositRequestedConsumer).Assembly);
            })
            .StartAsync();
    }

    public async Task InitializeAsync()
    {
        _connectionString = await TestPostgres.CreateDatabaseAsync();
        _host = await StartAsync();
        DepositProbe.Services = _host.Services;
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<AccountId> OpenAccountAsync()
    {
        var account = Account.Open();
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return account.Id;
    }

    private async Task<int> BalanceAsync(AccountId id)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(id))!.Balance;
    }

    private async Task<bool> ConsumedAsync(Guid eventId)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM koto.consumed_messages WHERE consumer = $1 AND message_id = $2 AND completed_at IS NOT NULL",
            connection);
        command.Parameters.AddWithValue(typeof(DepositRequestedConsumer).FullName!);
        command.Parameters.AddWithValue(eventId);
        return (long)(await command.ExecuteScalarAsync())! == 1;
    }

    private async Task<DepositRequested> RequestDepositAsync(AccountId account, int coins, bool attemptsMayFail = true)
    {
        var requested = new DepositRequested { AccountId = account.Value, Coins = coins, OccurredAt = DateTimeOffset.UnixEpoch };
        await PublishAndWaitAsync(requested, attemptsMayFail);
        return requested;
    }

    /// <summary>
    /// Publishes and returns once Wolverine is done with everything the publish started: the consumer ran, its retries
    /// included, and the message succeeded or went to the dead letters. Nothing of it runs later. A failed attempt is
    /// part of some scenarios here, so exceptions do not fail the session; the checks after it do. A scenario whose
    /// message must be handled in one attempt says so: then an exception that reaches Wolverine fails the session.
    /// </summary>
    private Task<ITrackedSession> PublishAndWaitAsync(object message, bool attemptsMayFail = true)
    {
        var session = _host.TrackActivity().Timeout(TimeSpan.FromSeconds(30));
        if (attemptsMayFail)
            session = session.DoNotAssertOnExceptionsDetected();
        return session.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(message).AsTask()));
    }

    // review3-runtime blocker 1: the mark used to be written before Marten committed, so a commit that lost a race left
    // the event "processed" and the deposit lost. Now the command repeats and the mark commits with its work.
    [Fact]
    public async Task A_consumer_whose_command_loses_a_version_race_once_deposits_exactly_once()
    {
        var account = await OpenAccountAsync();
        DepositProbe.RivalOnce[account.Value] = true;

        // One attempt of the message: the repeat is the command's (TransactionBehavior), no exception reaches Wolverine.
        var requested = await RequestDepositAsync(account, 10, attemptsMayFail: false);

        (await BalanceAsync(account)).Should().Be(10);
        DepositProbe.Runs[account.Value].Should().Be(2, "the command lost the race and ran again");
        DepositProbe.Deliveries[account.Value].Should().Be(1, "the repeat is the command's: the mark rode with the attempt that committed");
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
    }

    // The mark goes into the command's transaction: a commit that fails after the mark was written rolls the mark back
    // too, and Wolverine's retry does the work.
    [Fact]
    public async Task A_consumer_whose_commit_fails_after_the_mark_is_processed_again_and_deposits_once()
    {
        var account = await OpenAccountAsync();
        DepositProbe.FailCommitOnce[account.Value] = true;

        var requested = await RequestDepositAsync(account, 10);

        (await BalanceAsync(account)).Should().Be(10);
        DepositProbe.Runs[account.Value].Should().Be(2, "Wolverine retried the message after the failed commit");
        (await ConsumedAsync(requested.EventId)).Should().BeTrue();
    }

    [Fact]
    public async Task The_same_event_delivered_twice_deposits_once()
    {
        var account = await OpenAccountAsync();

        var requested = await RequestDepositAsync(account, 10);
        (await BalanceAsync(account)).Should().Be(10);
        await PublishAndWaitAsync(requested);   // the same event again, handled to the end

        (await BalanceAsync(account)).Should().Be(10);
        DepositProbe.Runs[account.Value].Should().Be(1);
    }

    // review3-runtime blocker 2: a Wolverine handler with IDocumentSession and a command had its message dropped. Such a
    // handler no longer starts.
    [Fact]
    public async Task A_wolverine_handler_that_takes_the_session_or_the_unit_of_work_stops_the_start()
    {
        var start = () => StartAsync(opts =>
        {
            opts.Discovery.IncludeType(typeof(NotesWithTheSession));
            opts.Discovery.IncludeType(typeof(NotesWithTheUnitOfWork));
            opts.Discovery.IncludeType(typeof(NotesWithTheStore));
        });

        var thrown = (await start.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain("only the Koto unit of work commits")
            .And.Contain(nameof(NotesWithTheSession)).And.Contain("IDocumentSession")
            .And.Contain(nameof(NotesWithTheStore)).And.Contain("takes IDocumentStore")
            .And.Contain(nameof(NotesWithTheUnitOfWork)).And.Contain("IUnitOfWork");
    }

    [Fact]
    public void Koto_command_handlers_are_not_wolverine_handlers()
    {
        var graph = _host.Services.GetRequiredService<Wolverine.Runtime.Handlers.HandlerGraph>();

        graph.Chains.Should().NotContain(chain => chain.MessageType == typeof(Deposit));
        graph.Chains.Should().Contain(chain => chain.MessageType == typeof(DepositRequested));
    }

    // Runtime B2 of the 2026-12 review: an integration event leaves with the commit of the Marten session, never
    // without it.
    [Fact]
    public async Task An_integration_event_of_a_command_that_failed_does_not_leave_the_service()
    {
        var label = Guid.NewGuid().ToString("N");

        (await SendAsync(new OpenAndAnnounceCommand(label, Fail: true))).IsFailure.Should().BeTrue();

        await Task.Delay(TimeSpan.FromSeconds(3));
        AccountAnnouncedHandler.Count(label).Should().Be(0);
    }

    [Fact]
    public async Task An_integration_event_of_a_command_that_succeeded_leaves_once_with_the_commit()
    {
        var label = Guid.NewGuid().ToString("N");

        (await SendAsync(new OpenAndAnnounceCommand(label, Fail: false))).IsSuccess.Should().BeTrue();

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && AccountAnnouncedHandler.Count(label) == 0)
            await Task.Delay(100);
        await Task.Delay(TimeSpan.FromSeconds(2));
        AccountAnnouncedHandler.Count(label).Should().Be(1);
    }

    // Owner's decision 4 of round 4: Wolverine's publish drops a message without a route in silence. The commit sends,
    // so an event nobody receives rolls the command back with an exception that says what to do.
    [Fact]
    public async Task An_integration_event_without_a_route_rolls_the_command_back_and_says_what_to_do()
    {
        var id = Guid.NewGuid();

        var act = () => SendAsync(new OpenAndIssueReceiptCommand(id));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*ReceiptIssuedV1 has no route*")
            .WithMessage("*PublishIntegrationEvents(typeof(ReceiptIssuedV1).Assembly)*")
            .WithInnerException<Wolverine.Runtime.Routing.IndeterminateRoutesException>();
        await using var scope = _host.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(new AccountId(id)))
            .Should().BeNull();
    }

    private async Task<AppResult> SendAsync(ICommand command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    [Fact]
    public async Task A_service_with_Marten_and_the_Wolverine_outbox_starts_and_commits_events()
    {
        var account = Account.Open();
        account.Move(5);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        await using var read = _host.Services.CreateAsyncScope();
        var stored = await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id);
        stored!.Balance.Should().Be(5);
    }
}
