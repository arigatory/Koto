using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Ledger;

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value);

/// <summary>An account raises no domain events: a save past the unit of work is not stopped by the events guard.</summary>
public sealed class Account : AggregateRoot<AccountId>
{
    private Account()
    {
    }

    public string Owner { get; private set; } = "";

    public static Account Open(AccountId id, string owner) => new() { Id = id, Owner = owner };
}

public sealed class LedgerDb(DbContextOptions<LedgerDb> options) : KotoDbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Account>().HasKey(a => a.Id);
    }
}

// ── The one road: commands ──

public sealed record OpenAccount(Guid Id, string Owner) : ICommand;

public sealed class OpenAccountHandler(IRepository<Account, AccountId> accounts) : ICommandHandler<OpenAccount>
{
    public Task<AppResult> HandleAsync(OpenAccount command, CancellationToken ct = default)
    {
        accounts.Add(Account.Open(new AccountId(command.Id), command.Owner));
        return Task.FromResult<AppResult>(Result.Ok);
    }
}

/// <summary>Saves the context itself in the middle of the command: inside its transaction this only flushes (C9).</summary>
public sealed record OpenAccountAndFlush(Guid Id, string Owner) : ICommand;

public sealed class OpenAccountAndFlushHandler(LedgerDb db) : ICommandHandler<OpenAccountAndFlush>
{
    public async Task<AppResult> HandleAsync(OpenAccountAndFlush command, CancellationToken ct = default)
    {
        db.Accounts.Add(Account.Open(new AccountId(command.Id), command.Owner));
        await db.SaveChangesAsync(ct);
        return Result.Ok;
    }
}

public sealed record AccountOpened : IntegrationEvent
{
    public const string Topic = "ledger.account-opened";

    public Guid AccountId { get; init; }

    public string Owner { get; init; } = "";
}

/// <summary>Opens an account and tells the other services: the event leaves through the outbox with the commit.</summary>
public sealed record OpenAndAnnounce(Guid Id, string Owner) : ICommand;

public sealed class OpenAndAnnounceHandler(IRepository<Account, AccountId> accounts, IIntegrationEventPublisher publisher)
    : ICommandHandler<OpenAndAnnounce>
{
    public async Task<AppResult> HandleAsync(OpenAndAnnounce command, CancellationToken ct = default)
    {
        accounts.Add(Account.Open(new AccountId(command.Id), command.Owner));
        await publisher.PublishAsync(
            new AccountOpened { AccountId = command.Id, Owner = command.Owner, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        return Result.Ok;
    }
}

// ── The one road: Wolverine handlers that send commands ──

public sealed record AccountRequested : IntegrationEvent
{
    public Guid AccountId { get; init; }

    public string Owner { get; init; } = "";
}

/// <summary>A consumer the Koto way: the event becomes one command, the mark commits in its transaction.</summary>
public sealed class AccountRequestedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<AccountRequested>> logger)
    : IntegrationEventConsumerBase<AccountRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(AccountRequested requested, CancellationToken ct) =>
        new(new OpenAccount(requested.AccountId, requested.Owner));
}

/// <summary>
/// Consumes the event a command published: its message comes from the local queue Wolverine fills at the commit of
/// that command, and it opens a second account for the same owner.
/// </summary>
public sealed class WelcomeOnOpening(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<AccountOpened>> logger)
    : IntegrationEventConsumerBase<AccountOpened>(dispatcher, store, logger)
{
    public static Guid BonusOf(Guid account) => new(account.ToByteArray().Reverse().ToArray());

    protected override ValueTask<ICommandBase> ToCommandAsync(AccountOpened opened, CancellationToken ct) =>
        new(new OpenAccount(BonusOf(opened.AccountId), "bonus:" + opened.Owner));
}

public sealed record OpenAccountMessage(Guid Id, string Owner);

/// <summary>A plain Wolverine handler: it sends a command through the dispatcher.</summary>
public static class OpenAccountMessageHandler
{
    public static async Task Handle(OpenAccountMessage message, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.SendAsync(new OpenAccount(message.Id, message.Owner), ct);
        if (result.IsFailure)
            throw new InvalidOperationException(result.FirstError.Code);
    }
}

public sealed record OpenTwoAccountsMessage(Guid First, Guid Second, string Owner);

/// <summary>Two commands in a row from one handler, each in its own transaction; the second flushes by itself.</summary>
public static class OpenTwoAccountsMessageHandler
{
    public static async Task Handle(OpenTwoAccountsMessage message, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        _ = await dispatcher.SendAsync(new OpenAccount(message.First, message.Owner), ct);
        _ = await dispatcher.SendAsync(new OpenAccountAndFlush(message.Second, message.Owner), ct);
    }
}

public sealed record OpenAndAnnounceMessage(Guid Id, string Owner);

/// <summary>The command publishes an integration event: Wolverine's outbox is flushed inside the commit.</summary>
public static class OpenAndAnnounceMessageHandler
{
    public static async Task Handle(OpenAndAnnounceMessage message, ICqrsDispatcher dispatcher, CancellationToken ct) =>
        _ = await dispatcher.SendAsync(new OpenAndAnnounce(message.Id, message.Owner), ct);
}

/// <summary>A scheduled job sends a command like a request does: its flow is not a Wolverine handler's.</summary>
public sealed class OpenAccountJob(ICqrsDispatcher dispatcher, ILogger<ScheduledJobBase> logger) : ScheduledJobBase(logger)
{
    public static readonly ConcurrentQueue<(Guid Id, string Owner)> Due = new();

    public override string JobId => "ledger.open-accounts";

    public override async Task ExecuteAsync(CancellationToken ct)
    {
        while (Due.TryDequeue(out var account))
            _ = await dispatcher.SendAsync(new OpenAccount(account.Id, account.Owner), ct);
    }
}

// ── Past the one road: a service that saves the context itself ──

public interface IAccountWriter
{
    Task OpenAsync(Guid id, string owner);

    void Open(Guid id, string owner);
}

/// <summary>Saves an account past the unit of work, the way the probe of review 5 did.</summary>
public sealed class AccountWriter(LedgerDb db) : IAccountWriter
{
    public async Task OpenAsync(Guid id, string owner)
    {
        db.Accounts.Add(Account.Open(new AccountId(id), owner));
        await db.SaveChangesAsync();
    }

    public void Open(Guid id, string owner)
    {
        db.Accounts.Add(Account.Open(new AccountId(id), owner));
        db.SaveChanges();
    }
}

// Named against Wolverine's conventions: a host finds them only when a test includes one.

public sealed record WriteThroughAFactory(Guid Id, string Owner, bool Sync = false);

/// <summary>The writer is registered with a factory: <c>AddScoped&lt;IAccountWriter&gt;(sp => …)</c>.</summary>
public sealed class WritesThroughAFactory(IAccountWriter writer)
{
    public async Task Handle(WriteThroughAFactory message)
    {
        if (message.Sync)
            writer.Open(message.Id, message.Owner);
        else
            await writer.OpenAsync(message.Id, message.Owner);
    }
}

public sealed record WriteThroughAKeyedService(Guid Id, string Owner);

public static class WritesThroughAKeyedService
{
    public const string Key = "ledger";

    public static Task Handle(WriteThroughAKeyedService message, [FromKeyedServices(Key)] IAccountWriter writer) =>
        writer.OpenAsync(message.Id, message.Owner);
}

public sealed record WriteThroughEnumerable(Guid Id, string Owner);

public static class WritesThroughEnumerable
{
    public static Task Handle(WriteThroughEnumerable message, IEnumerable<IAccountWriter> writers) =>
        writers.First().OpenAsync(message.Id, message.Owner);
}

public sealed record WriteThroughTheContexts(Guid Id, string Owner);

/// <summary>The form of the probe: <c>IEnumerable&lt;LedgerDb&gt;</c>, which the container resolves by itself.</summary>
public static class WritesThroughTheContexts
{
    public static async Task Handle(WriteThroughTheContexts message, IEnumerable<LedgerDb> contexts)
    {
        var db = contexts.First();
        db.Accounts.Add(Account.Open(new AccountId(message.Id), message.Owner));
        await db.SaveChangesAsync();
    }
}

public sealed record WriteAfterLeaving(Guid Id, string Owner);

/// <summary>
/// Tries to switch the sensor off before it writes (review of round 5, В1 and its recheck). The only runs a handler
/// can end are the ones it entered itself: it leaves one twice, two out of order, one in a method it awaits, and one
/// more after that.
/// </summary>
public sealed class LeavesThenWrites(IAccountWriter writer)
{
    public async Task Handle(WriteAfterLeaving message)
    {
        var own = WolverineHandlerFlow.Enter(typeof(WriteAfterLeaving));
        WolverineHandlerFlow.Leave(own);
        WolverineHandlerFlow.Leave(own);

        var outer = WolverineHandlerFlow.Enter(typeof(WriteAfterLeaving));
        var inner = WolverineHandlerFlow.Enter(typeof(WriteAfterLeaving));
        WolverineHandlerFlow.Leave(outer);
        WolverineHandlerFlow.Leave(inner);

        // What an awaited method does to the flow does not come back: this flow keeps the run, which is over now.
        await LeaveElsewhereAsync(WolverineHandlerFlow.Enter(typeof(WriteAfterLeaving)));
        WolverineHandlerFlow.Leave(WolverineHandlerFlow.Enter(typeof(WriteAfterLeaving)));

        await writer.OpenAsync(message.Id, message.Owner);
    }

    private static async Task LeaveElsewhereAsync(WolverineHandlerFlow.Run run)
    {
        await Task.Yield();
        WolverineHandlerFlow.Leave(run);
    }
}

public sealed record WriteThenOpen(Guid Id, Guid Second, string Owner);

/// <summary>Sends a command (allowed), then saves by itself in the same flow (not allowed).</summary>
public sealed class WritesAfterItsCommand(IAccountWriter writer, ICqrsDispatcher dispatcher)
{
    public async Task Handle(WriteThenOpen message, CancellationToken ct)
    {
        _ = await dispatcher.SendAsync(new OpenAccount(message.Id, message.Owner), ct);
        await writer.OpenAsync(message.Second, message.Owner);
    }
}

public sealed record AccountAudited : IntegrationEvent
{
    public Guid AccountId { get; init; }

    public string Owner { get; init; } = "";
}

/// <summary>A consumer that writes in <c>ToCommandAsync</c>, before its command: past the one road.</summary>
public sealed class WritesInToCommand(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<AccountAudited>> logger,
    IAccountWriter writer)
    : IntegrationEventConsumerBase<AccountAudited>(dispatcher, store, logger)
{
    public static Guid AuditOf(Guid account) => new(account.ToByteArray().Reverse().ToArray());

    protected override async ValueTask<ICommandBase> ToCommandAsync(AccountAudited audited, CancellationToken ct)
    {
        await writer.OpenAsync(AuditOf(audited.AccountId), "audit:" + audited.Owner);
        return new OpenAccount(audited.AccountId, audited.Owner);
    }
}

public sealed record WriteInMiddleware(Guid Id, string Owner);

public static class RecordsTheMiddlewareMessage
{
    public static void Handle(WriteInMiddleware message)
    {
    }
}

/// <summary>A middleware of the service that saves before the handler runs.</summary>
public static class WritingMiddleware
{
    public static async Task BeforeAsync(Envelope envelope, IAccountWriter writer)
    {
        if (envelope.Message is WriteInMiddleware message)
            await writer.OpenAsync(message.Id, message.Owner);
    }
}

public sealed class NotYet() : Exception("The prerequisite is not there yet.");

public sealed record RetryThenOpen(Guid Id, string Owner, bool Write);

/// <summary>Fails its first attempt; the second, which Wolverine scheduled, sends a command or writes past it.</summary>
public sealed class RetriesThenOpens(IAccountWriter writer, ICqrsDispatcher dispatcher)
{
    public static readonly ConcurrentDictionary<Guid, int> Attempts = new();

    public async Task Handle(RetryThenOpen message, CancellationToken ct)
    {
        if (Attempts.AddOrUpdate(message.Id, 1, (_, n) => n + 1) == 1)
            throw new NotYet();
        if (message.Write)
            await writer.OpenAsync(message.Id, message.Owner);
        else
            _ = await dispatcher.SendAsync(new OpenAccount(message.Id, message.Owner), ct);
    }
}
