using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Parcels;

public sealed record ParcelId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static ParcelId New() => new(Guid.NewGuid());
}

public sealed record ParcelShipped(ParcelId ParcelId, string Label) : DomainEvent;

/// <summary>Nobody in the service reacts to the weight yet: marked, so it needs no handler.</summary>
[NoHandler]
public sealed record ParcelWeighed(ParcelId ParcelId, int Grams) : DomainEvent;

public sealed class Parcel : AggregateRoot<ParcelId>
{
    private Parcel()
    {
    }

    public string Label { get; private set; } = "";

    public static Parcel Ship(string label)
    {
        var parcel = new Parcel { Id = ParcelId.New(), Label = label };
        parcel.AddDomainEvent(new ParcelShipped(parcel.Id, label));
        parcel.AddDomainEvent(new ParcelWeighed(parcel.Id, 500));
        return parcel;
    }
}

public sealed class ParcelDb(DbContextOptions<ParcelDb> options) : KotoDbContext(options)
{
    public DbSet<Parcel> Parcels => Set<Parcel>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Parcel>().HasKey(p => p.Id);
    }
}

/// <summary>What the Wolverine subscribers received, by label: every test uses its own label.</summary>
public static class Deliveries
{
    private static readonly ConcurrentDictionary<string, int> Counts = new();

    public static void Record(string label) => Counts.AddOrUpdate(label, 1, (_, n) => n + 1);

    public static int Of(string label) => Counts.GetValueOrDefault(label);

    /// <summary>Waits until <paramref name="label"/> was delivered, then a little longer to see a second delivery.</summary>
    public static async Task<int> SettleAsync(string label, bool expectAny = true)
    {
        var deadline = DateTime.UtcNow.AddSeconds(expectAny ? 20 : 3);
        while (DateTime.UtcNow < deadline && Of(label) == 0)
            await Task.Delay(100);
        await Task.Delay(TimeSpan.FromSeconds(2));
        return Of(label);
    }
}

// ── Commands ──

public sealed record ShipParcelCommand(string Label) : ICommand;

public sealed class ShipParcelCommandHandler(IRepository<Parcel, ParcelId> parcels) : ICommandHandler<ShipParcelCommand>
{
    public Task<AppResult> HandleAsync(ShipParcelCommand command, CancellationToken ct = default)
    {
        parcels.Add(Parcel.Ship(command.Label));
        return Task.FromResult<AppResult>(Result.Ok);
    }
}

public sealed record ParcelRejected(string Label) : Error("parcels.parcel.rejected", "The parcel was rejected.");

/// <summary>Ships a parcel, announces it to other services, and then fails or succeeds as told.</summary>
public sealed record AnnounceParcelCommand(string Label, bool Fail) : ICommand;

public sealed class AnnounceParcelCommandHandler(IRepository<Parcel, ParcelId> parcels, IIntegrationEventPublisher publisher)
    : ICommandHandler<AnnounceParcelCommand>
{
    public async Task<AppResult> HandleAsync(AnnounceParcelCommand command, CancellationToken ct = default)
    {
        parcels.Add(Parcel.Ship(command.Label));
        await publisher.PublishAsync(new ParcelAnnounced { Label = command.Label, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        if (command.Fail)
            return new ParcelRejected(command.Label);
        return Result.Ok;
    }
}

public sealed record CountParcelsQuery(string Label) : IQuery<int>;

public sealed class CountParcelsQueryHandler(ParcelDb db) : IQueryHandler<CountParcelsQuery, int>
{
    public async Task<AppResult<int>> HandleAsync(CountParcelsQuery query, CancellationToken ct = default) =>
        await db.Parcels.CountAsync(p => p.Label == query.Label, ct);
}

// ── Domain event → integration event, in the transaction of the command (ADR-040) ──

public sealed record ParcelShippedIntegrationEvent : IntegrationEvent
{
    public const string Topic = "parcels.parcel-shipped";

    public string Label { get; init; } = "";
}

public sealed class AnnounceTheShipment(IIntegrationEventPublisher publisher) : IDomainEventHandler<ParcelShipped>
{
    public async Task<AppResult> HandleAsync(ParcelShipped shipped, CancellationToken ct)
    {
        await publisher.PublishAsync(new ParcelShippedIntegrationEvent { Label = shipped.Label, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        return Result.Ok;
    }
}

// ── Wolverine subscribers: they record what arrived and touch no storage ──

public static class ParcelShippedIntegrationEventHandler
{
    public static void Handle(ParcelShippedIntegrationEvent shipped) => Deliveries.Record("shipped:" + shipped.Label);
}

public sealed record ParcelAnnounced : IntegrationEvent
{
    public const string Topic = "parcels.parcel-announced";

    public string Label { get; init; } = "";
}

public static class ParcelAnnouncedHandler
{
    public static void Handle(ParcelAnnounced announced) => Deliveries.Record("integration:" + announced.Label);
}

/// <summary>An in-process subscriber that fails twice before it succeeds: a race with a prerequisite, say.</summary>
public sealed record FlakyParcelNote(string Label);

public static class FlakyParcelNoteHandler
{
    private static readonly ConcurrentDictionary<string, int> Attempts = new();

    public static void Handle(FlakyParcelNote note)
    {
        if (Attempts.AddOrUpdate(note.Label, 1, (_, n) => n + 1) <= 2)
            throw new InvalidOperationException("The prerequisite is not there yet.");
        Deliveries.Record("flaky:" + note.Label);
    }
}

// ── A consumer through a command (ADR-042) ──

public sealed record ParcelRequested : IntegrationEvent
{
    public string Label { get; init; } = "";
}

public sealed record RequestParcelCommand(string Label) : ICommand;

public sealed class RequestParcelCommandHandler(IRepository<Parcel, ParcelId> parcels) : ICommandHandler<RequestParcelCommand>
{
    public static readonly ConcurrentDictionary<string, int> Runs = new();

    public Task<AppResult> HandleAsync(RequestParcelCommand command, CancellationToken ct = default)
    {
        Runs.AddOrUpdate(command.Label, 1, (_, n) => n + 1);
        if (command.Label.StartsWith("refuse", StringComparison.Ordinal))
            return Task.FromResult<AppResult>(new ParcelRejected(command.Label));
        parcels.Add(Parcel.Ship(command.Label));
        return Task.FromResult<AppResult>(Result.Ok);
    }
}

public sealed class ParcelRequestedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelRequested>> logger)
    : IntegrationEventConsumerBase<ParcelRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(ParcelRequested requested, CancellationToken ct) => new(new RequestParcelCommand(requested.Label));
}

// ── Consumers named freely, and one that waits for its prerequisite (review4) ──

public sealed record ParcelGifted : IntegrationEvent
{
    public string Label { get; init; } = "";
}

/// <summary>Named like the example in the docs of the base class: no <c>Consumer</c> suffix.</summary>
public sealed class GiftAParcel(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelGifted>> logger)
    : IntegrationEventConsumerBase<ParcelGifted>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(ParcelGifted gifted, CancellationToken ct) => new(new RequestParcelCommand(gifted.Label));
}

public sealed record ParcelAwaited : IntegrationEvent
{
    public string Label { get; init; } = "";
}

/// <summary>"refuse-*" parcels are refused with <see cref="ParcelRejected"/>: here that means "too early".</summary>
public sealed class ParcelAwaitedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelAwaited>> logger)
    : IntegrationEventConsumerBase<ParcelAwaited>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(ParcelAwaited awaited, CancellationToken ct) => new(new RequestParcelCommand(awaited.Label));

    protected override bool IsTooEarly(IReadOnlyList<Error> errors) => errors.Any(e => e is ParcelRejected);
}

// ── A consumer that commits inside ToCommandAsync (owner decision 5.2): its message must commit once ──

public sealed record ParcelSplit : IntegrationEvent
{
    public string Label { get; init; } = "";
}

/// <summary>Sends the first half itself instead of returning one command: the commit of that half throws.</summary>
public sealed class SplitAParcel : IntegrationEventConsumerBase<ParcelSplit>
{
    private readonly ICqrsDispatcher _dispatcher;

    public SplitAParcel(
        ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelSplit>> logger)
        : base(dispatcher, store, logger) => _dispatcher = dispatcher;

    protected override async ValueTask<ICommandBase> ToCommandAsync(ParcelSplit split, CancellationToken ct)
    {
        _ = await _dispatcher.SendAsync(new RequestParcelCommand(split.Label + "-first"), ct);
        return new RequestParcelCommand(split.Label + "-second");
    }
}
