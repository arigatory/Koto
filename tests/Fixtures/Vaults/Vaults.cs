using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Scheduling;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Vaults;

public sealed record VaultId(Guid Value) : StronglyTypedId<Guid>(Value);

[NoHandler]
public sealed record VaultOpened(Guid VaultId, string Owner) : DomainEvent;

public sealed class Vault : EventSourcedAggregateRoot<VaultId>
{
    private Vault()
    {
    }

    public string Owner { get; private set; } = "";

    public static Vault Open(Guid id, string owner)
    {
        var vault = new Vault();
        vault.RaiseEvent(new VaultOpened(id, owner));
        return vault;
    }

    protected override void Apply(IDomainEvent @event)
    {
        if (@event is VaultOpened opened)
        {
            Id = new VaultId(opened.VaultId);
            Owner = opened.Owner;
        }
    }
}

/// <summary>A document next to the streams; the service registers it (<c>opts.Schema.For&lt;VaultNote&gt;()</c>).</summary>
public sealed record VaultNote(string Id);

// ── The one road: commands ──

public sealed record OpenVault(Guid Id, string Owner) : ICommand;

public sealed class OpenVaultHandler(IEventSourcedRepository<Vault, VaultId> vaults) : ICommandHandler<OpenVault>
{
    public Task<AppResult> HandleAsync(OpenVault command, CancellationToken ct = default)
    {
        vaults.Append(Vault.Open(command.Id, command.Owner));
        return Task.FromResult<AppResult>(Result.Ok);
    }
}

/// <summary>Opens a vault and stores a document in the session; the unit of work commits both.</summary>
public sealed record OpenVaultWithANote(Guid Id, string Owner) : ICommand;

public sealed class OpenVaultWithANoteHandler(IEventSourcedRepository<Vault, VaultId> vaults, IDocumentSession session)
    : ICommandHandler<OpenVaultWithANote>
{
    public Task<AppResult> HandleAsync(OpenVaultWithANote command, CancellationToken ct = default)
    {
        vaults.Append(Vault.Open(command.Id, command.Owner));
        session.Store(new VaultNote(command.Id.ToString()));
        return Task.FromResult<AppResult>(Result.Ok);
    }
}

public sealed record VaultAnnounced : IntegrationEvent
{
    public const string Topic = "vaults.vault-announced";

    public Guid VaultId { get; init; }

    public string Owner { get; init; } = "";
}

/// <summary>Opens a vault and tells the other services: the event leaves through the outbox with the commit.</summary>
public sealed record OpenAndAnnounce(Guid Id, string Owner) : ICommand;

public sealed class OpenAndAnnounceHandler(IEventSourcedRepository<Vault, VaultId> vaults, IIntegrationEventPublisher publisher)
    : ICommandHandler<OpenAndAnnounce>
{
    public async Task<AppResult> HandleAsync(OpenAndAnnounce command, CancellationToken ct = default)
    {
        vaults.Append(Vault.Open(command.Id, command.Owner));
        await publisher.PublishAsync(
            new VaultAnnounced { VaultId = command.Id, Owner = command.Owner, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        return Result.Ok;
    }
}

// ── The one road: Wolverine handlers that send commands ──

public sealed record VaultRequested : IntegrationEvent
{
    public Guid VaultId { get; init; }

    public string Owner { get; init; } = "";
}

/// <summary>A consumer the Koto way: the event becomes one command, the mark commits in its transaction.</summary>
public sealed class VaultRequestedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<VaultRequested>> logger)
    : IntegrationEventConsumerBase<VaultRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(VaultRequested requested, CancellationToken ct) =>
        new(new OpenVault(requested.VaultId, requested.Owner));
}

/// <summary>
/// Consumes the event a command published: its message comes from the local queue Wolverine fills at the commit of
/// that command, and it opens a second vault for the same owner.
/// </summary>
public sealed class WelcomeOnOpening(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<VaultAnnounced>> logger)
    : IntegrationEventConsumerBase<VaultAnnounced>(dispatcher, store, logger)
{
    public static Guid BonusOf(Guid vault) => new(vault.ToByteArray().Reverse().ToArray());

    protected override ValueTask<ICommandBase> ToCommandAsync(VaultAnnounced announced, CancellationToken ct) =>
        new(new OpenVault(BonusOf(announced.VaultId), "bonus:" + announced.Owner));
}

public sealed record OpenVaultMessage(Guid Id, string Owner);

/// <summary>A plain Wolverine handler: it sends a command through the dispatcher.</summary>
public static class OpenVaultMessageHandler
{
    public static async Task Handle(OpenVaultMessage message, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.SendAsync(new OpenVault(message.Id, message.Owner), ct);
        if (result.IsFailure)
            throw new InvalidOperationException(result.FirstError.Code);
    }
}

public sealed record OpenTwoVaultsMessage(Guid First, Guid Second, string Owner);

/// <summary>Two commands in a row from one handler, each in its own transaction.</summary>
public static class OpenTwoVaultsMessageHandler
{
    public static async Task Handle(OpenTwoVaultsMessage message, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        _ = await dispatcher.SendAsync(new OpenVault(message.First, message.Owner), ct);
        _ = await dispatcher.SendAsync(new OpenVaultWithANote(message.Second, message.Owner), ct);
    }
}

public sealed record OpenAndAnnounceMessage(Guid Id, string Owner);

/// <summary>The command publishes an integration event: Wolverine's outbox rides the session's save, inside the commit.</summary>
public static class OpenAndAnnounceMessageHandler
{
    public static async Task Handle(OpenAndAnnounceMessage message, ICqrsDispatcher dispatcher, CancellationToken ct) =>
        _ = await dispatcher.SendAsync(new OpenAndAnnounce(message.Id, message.Owner), ct);
}

/// <summary>A scheduled job sends a command like a request does: its flow is not a Wolverine handler's.</summary>
public sealed class OpenVaultJob(ICqrsDispatcher dispatcher, ILogger<ScheduledJobBase> logger) : ScheduledJobBase(logger)
{
    public static readonly ConcurrentQueue<(Guid Id, string Owner)> Due = new();

    public override string JobId => "vaults.open-vaults";

    public override async Task ExecuteAsync(CancellationToken ct)
    {
        while (Due.TryDequeue(out var vault))
            _ = await dispatcher.SendAsync(new OpenVault(vault.Id, vault.Owner), ct);
    }
}

// ── Past the one road: services that save a session themselves ──

public interface IVaultWriter
{
    Task OpenAsync(Guid id, string owner);
}

/// <summary>Saves the scope's session past the unit of work.</summary>
public sealed class SessionVaultWriter(IDocumentSession session) : IVaultWriter
{
    public async Task OpenAsync(Guid id, string owner)
    {
        session.Events.StartStream<Vault>(id, new VaultOpened(id, owner));
        await session.SaveChangesAsync();
    }
}

/// <summary>Opens a session of its own from the store and saves it (review4-runtime 5).</summary>
public sealed class StoreVaultWriter(IDocumentStore store) : IVaultWriter
{
    public async Task OpenAsync(Guid id, string owner)
    {
        await using var session = store.LightweightSession();
        session.Events.StartStream<Vault>(id, new VaultOpened(id, owner));
        await session.SaveChangesAsync();
    }
}

// Named against Wolverine's conventions: a host finds them only when a test includes one.

public sealed record WriteThroughAFactory(Guid Id, string Owner);

/// <summary>The writer is registered with a factory: <c>AddScoped&lt;IVaultWriter&gt;(sp => …)</c>.</summary>
public sealed class WritesThroughAFactory(IVaultWriter writer)
{
    public Task Handle(WriteThroughAFactory message) => writer.OpenAsync(message.Id, message.Owner);
}

public sealed record WriteThroughAKeyedService(Guid Id, string Owner);

/// <summary>The keyed writer opens its own session from the store.</summary>
public static class WritesThroughAKeyedService
{
    public const string Key = "store";

    public static Task Handle(WriteThroughAKeyedService message, [FromKeyedServices(Key)] IVaultWriter writer) =>
        writer.OpenAsync(message.Id, message.Owner);
}

public sealed record WriteThroughEnumerable(Guid Id, string Owner);

public static class WritesThroughEnumerable
{
    public static Task Handle(WriteThroughEnumerable message, IEnumerable<IVaultWriter> writers) =>
        writers.First().OpenAsync(message.Id, message.Owner);
}

public sealed record WriteThroughTheSessions(Guid Id, string Owner);

/// <summary>The form of the probe: <c>IEnumerable&lt;IDocumentSession&gt;</c>, which the container resolves by itself.</summary>
public static class WritesThroughTheSessions
{
    public static async Task Handle(WriteThroughTheSessions message, IEnumerable<IDocumentSession> sessions)
    {
        var session = sessions.First();
        session.Events.StartStream<Vault>(message.Id, new VaultOpened(message.Id, message.Owner));
        await session.SaveChangesAsync();
    }
}

public sealed record WriteAfterLeaving(Guid Id, string Owner);

/// <summary>
/// Tries to switch the sensor off before it writes (review of round 5, В1 and its recheck). The only runs a handler
/// can end are the ones it entered itself: it leaves one twice, two out of order, one in a method it awaits, and one
/// more after that.
/// </summary>
public sealed class LeavesThenWrites(IVaultWriter writer)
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
public sealed class WritesAfterItsCommand(IVaultWriter writer, ICqrsDispatcher dispatcher)
{
    public async Task Handle(WriteThenOpen message, CancellationToken ct)
    {
        _ = await dispatcher.SendAsync(new OpenVault(message.Id, message.Owner), ct);
        await writer.OpenAsync(message.Second, message.Owner);
    }
}

public sealed record VaultAudited : IntegrationEvent
{
    public Guid VaultId { get; init; }

    public string Owner { get; init; } = "";
}

/// <summary>A consumer that writes in <c>ToCommandAsync</c>, before its command: past the one road.</summary>
public sealed class WritesInToCommand(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<VaultAudited>> logger,
    IVaultWriter writer)
    : IntegrationEventConsumerBase<VaultAudited>(dispatcher, store, logger)
{
    public static Guid AuditOf(Guid vault) => new(vault.ToByteArray().Reverse().ToArray());

    protected override async ValueTask<ICommandBase> ToCommandAsync(VaultAudited audited, CancellationToken ct)
    {
        await writer.OpenAsync(AuditOf(audited.VaultId), "audit:" + audited.Owner);
        return new OpenVault(audited.VaultId, audited.Owner);
    }
}

public sealed class NotYet() : Exception("The prerequisite is not there yet.");

public sealed record RetryThenOpen(Guid Id, string Owner, bool Write);

/// <summary>Fails its first attempt; the second, which Wolverine scheduled, sends a command or writes past it.</summary>
public sealed class RetriesThenOpens(IVaultWriter writer, ICqrsDispatcher dispatcher)
{
    public static readonly ConcurrentDictionary<Guid, int> Attempts = new();

    public async Task Handle(RetryThenOpen message, CancellationToken ct)
    {
        if (Attempts.AddOrUpdate(message.Id, 1, (_, n) => n + 1) == 1)
            throw new NotYet();
        if (message.Write)
            await writer.OpenAsync(message.Id, message.Owner);
        else
            _ = await dispatcher.SendAsync(new OpenVault(message.Id, message.Owner), ct);
    }
}
