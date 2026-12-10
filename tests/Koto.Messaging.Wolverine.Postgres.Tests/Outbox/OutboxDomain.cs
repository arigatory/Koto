using System.Collections.Concurrent;
using Koto.Application;
using Koto.Domain;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine;
using Microsoft.EntityFrameworkCore;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

// A parcel service written the way a Koto service is written: an EF Core aggregate that raises a domain event,
// in-process handlers, an integration event published by a command handler.

public sealed record ParcelId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static ParcelId New() => new(Guid.NewGuid());
}

public sealed record ParcelShipped(ParcelId ParcelId, string Label) : DomainEvent;

/// <summary>Nobody in the service reacts to the weight yet: marked, so it needs no handler.</summary>
[NotPublished]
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

/// <summary>What the in-process handlers received, by label: every test uses its own label.</summary>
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

public static class ParcelShippedHandler
{
    public static void Handle(ParcelShipped shipped) => Deliveries.Record("domain:" + shipped.Label);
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

/// <summary>A Wolverine message handled by a Wolverine handler that takes Koto's ports.</summary>
public sealed record ShipParcelMessage(string Label);

public static class ShipParcelMessageHandler
{
    public static async Task Handle(
        ShipParcelMessage message, IRepository<Parcel, ParcelId> parcels, IUnitOfWork unitOfWork, CancellationToken ct)
    {
        parcels.Add(Parcel.Ship(message.Label));
        await unitOfWork.CommitAsync(ct);
    }
}

/// <summary>
/// The same handler under Wolverine's EF Core transactional middleware (what <c>AutoApplyTransactions()</c> applies to
/// every handler; the attribute names the context because <c>AddKotoEFCore</c> registers two).
/// </summary>
public sealed record ShipParcelInTransactionMessage(string Label);

public static class ShipParcelInTransactionMessageHandler
{
    [global::Wolverine.Attributes.Transactional(typeof(ParcelDb))]
    public static async Task Handle(
        ShipParcelInTransactionMessage message, IRepository<Parcel, ParcelId> parcels, IUnitOfWork unitOfWork, CancellationToken ct)
    {
        parcels.Add(Parcel.Ship(message.Label));
        await unitOfWork.CommitAsync(ct);
    }
}

/// <summary>
/// A Wolverine handler whose transaction Wolverine commits: it announces an integration event through the port and never
/// calls <see cref="IUnitOfWork.CommitAsync"/> (the review's docs-integrator found such an event was lost silently).
/// </summary>
public sealed record AnnounceParcelInTransactionMessage(string Label);

public static class AnnounceParcelInTransactionMessageHandler
{
    [global::Wolverine.Attributes.Transactional(typeof(ParcelDb))]
    public static async Task Handle(
        AnnounceParcelInTransactionMessage message,
        IRepository<Parcel, ParcelId> parcels,
        IIntegrationEventPublisher publisher,
        CancellationToken ct)
    {
        parcels.Add(Parcel.Ship(message.Label));
        await publisher.PublishAsync(new ParcelAnnounced { Label = message.Label, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
    }
}

/// <summary>A Wolverine handler that announces an integration event through the port and commits.</summary>
public sealed record AnnounceParcelMessage(string Label);

public static class AnnounceParcelMessageHandler
{
    public static async Task Handle(
        AnnounceParcelMessage message,
        IRepository<Parcel, ParcelId> parcels,
        IIntegrationEventPublisher publisher,
        IUnitOfWork unitOfWork,
        CancellationToken ct)
    {
        parcels.Add(Parcel.Ship(message.Label));
        await publisher.PublishAsync(new ParcelAnnounced { Label = message.Label, OccurredAt = DateTimeOffset.UnixEpoch }, ct);
        await unitOfWork.CommitAsync(ct);
    }
}

/// <summary>
/// A translator named not by Wolverine's convention (no <c>Handler</c> suffix): the base class makes it a handler.
/// </summary>
public sealed record ParcelShippedIntegrationEvent(string Label) : IntegrationEvent
{
    public const string Topic = "parcels.parcel-shipped";
}

public sealed class ParcelShippedTranslator : DomainEventTranslator<ParcelShipped, ParcelShippedIntegrationEvent>
{
    protected override ParcelShippedIntegrationEvent Translate(ParcelShipped shipped) => new(shipped.Label) { OccurredAt = DateTimeOffset.UnixEpoch };
}

public static class ParcelShippedIntegrationEventHandler
{
    public static readonly ConcurrentDictionary<string, Guid> EventIds = new();

    public static void Handle(ParcelShippedIntegrationEvent shipped)
    {
        EventIds[shipped.Label] = shipped.EventId;
        Deliveries.Record("translated:" + shipped.Label);
    }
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

/// <summary>A handler of the event marked [NotPublished]; not named by convention, so only a test includes it.</summary>
public static class ParcelWeighedAuditor
{
    public static void Handle(ParcelWeighed weighed) => Deliveries.Record("weighed:" + weighed.ParcelId.Value);
}
