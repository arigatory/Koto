using Koto.Application;
using EventRules.Domain;
using EventRules.Neighbour;
using Koto.Domain;

namespace EventRules;

/// <summary>Nobody handles it and it does not say so: the start stops.</summary>
public sealed record ParcelLost(Guid Parcel) : DomainEvent;

/// <summary>Says nobody handles it, but somebody does: the start stops.</summary>
[NoHandler]
public sealed record ParcelWeighed(Guid Parcel) : DomainEvent;

public sealed class AuditTheWeight : IDomainEventHandler<ParcelWeighed>
{
    public Task<AppResult> HandleAsync(ParcelWeighed domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

/// <summary>Handled: fine, but its handler needs a service nobody registered.</summary>
public sealed record ParcelShipped(Guid Parcel) : DomainEvent;

public interface ICourier;

public sealed class CallTheCourier(ICourier courier) : IDomainEventHandler<ParcelShipped>
{
    public ICourier Courier { get; } = courier;

    public Task<AppResult> HandleAsync(ParcelShipped domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

/// <summary>Nothing reacts and it says so: fine.</summary>
[NoHandler]
public sealed record ParcelLabelled(Guid Parcel) : DomainEvent;

/// <summary>Owner's decision 1: the mark is inherited — one base type of events per aggregate carries it.</summary>
[NoHandler]
public abstract record LedgerEvent : DomainEvent;

/// <summary>Inherits the mark and has no handler: fine.</summary>
public sealed record LedgerOpened(Guid Ledger) : LedgerEvent;

/// <summary>Inherits the mark but has a handler: the start stops and says to derive it from DomainEvent.</summary>
public sealed record LedgerClosed(Guid Ledger) : LedgerEvent;

public sealed class ArchiveTheLedger : IDomainEventHandler<LedgerClosed>
{
    public Task<AppResult> HandleAsync(LedgerClosed domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

/// <summary>Owner's decision 2: a handler that works with an aggregate makes its assembly a domain of the service.</summary>
public sealed record EmptyTheShelf(Guid Shelf) : ICommand;

public sealed class EmptyTheShelfHandler(IRepository<Shelf, ShelfId> shelves) : ICommandHandler<EmptyTheShelf>
{
    public async Task<AppResult> HandleAsync(EmptyTheShelf command, CancellationToken ct = default)
    {
        var shelf = await shelves.GetByIdAsync(new ShelfId(command.Shelf), ct);
        shelf?.Empty();
        return AppResult.Ok;
    }
}

/// <summary>Only refers to another context: that context's events are not this service's business.</summary>
public sealed class Catalogue
{
    public Rack? Rack { get; init; }
}

/// <summary>
/// Owner's decision A3 of round 4: a handler of a base type or an interface is never called (Koto looks the handlers of
/// an event up by its exact type), so the start stops instead of letting the rule silently not run.
/// </summary>
public sealed class AuditEveryLedgerEvent : IDomainEventHandler<LedgerEvent>
{
    public Task<AppResult> HandleAsync(LedgerEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

public sealed class AuditEveryEvent : IDomainEventHandler<DomainEvent>
{
    public Task<AppResult> HandleAsync(DomainEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

public sealed class AuditAnyEvent : IDomainEventHandler<IDomainEvent>
{
    public Task<AppResult> HandleAsync(IDomainEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

/// <summary>
/// Probe R5-2 of review 5: a concrete base event with a handler. An event derived from it is raised, the handler of
/// the base is never called, so the start stops.
/// </summary>
public record ParcelEvent(Guid Parcel) : DomainEvent;

public record ParcelMoved(Guid Parcel) : ParcelEvent(Parcel);

public sealed record ParcelDelivered(Guid Parcel) : ParcelMoved(Parcel);

public sealed class OnAnyParcelEvent : IDomainEventHandler<ParcelEvent>
{
    public Task<AppResult> HandleAsync(ParcelEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

public sealed class OnParcelMoved : IDomainEventHandler<ParcelMoved>
{
    public Task<AppResult> HandleAsync(ParcelMoved domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

public sealed class OnParcelDelivered : IDomainEventHandler<ParcelDelivered>
{
    public Task<AppResult> HandleAsync(ParcelDelivered domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

/// <summary>Lawful: a concrete base event marked [NoHandler] that nobody handles, with a derived event.</summary>
[NoHandler]
public record SealRecorded(Guid Parcel) : DomainEvent;

public sealed record SealBroken(Guid Parcel) : SealRecorded(Parcel);

/// <summary>Lawful: an abstract base with a handler for every leaf.</summary>
public abstract record CrateEvent(Guid Crate) : DomainEvent;

public sealed record CrateOpened(Guid Crate) : CrateEvent(Crate);

public sealed class OnCrateOpened : IDomainEventHandler<CrateOpened>
{
    public Task<AppResult> HandleAsync(CrateOpened domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

public sealed class OnShelfEvent : IDomainEventHandler<ShelfEvent>
{
    public Task<AppResult> HandleAsync(ShelfEvent domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

/// <summary>A generic event derived from a handled base counts too.</summary>
public sealed record ParcelTagged<TTag>(Guid Parcel, TTag Tag) : ParcelEvent(Parcel);

/// <summary>And so does a derived event that says nobody handles it: the handler of the base looks like "any of these".</summary>
[NoHandler]
public sealed record ParcelMisplaced(Guid Parcel) : ParcelEvent(Parcel);

/// <summary>A closed generic as the handled base.</summary>
public record Measured<TUnit>(Guid Parcel) : DomainEvent;

public sealed record MeasuredTwice<TUnit>(Guid Parcel) : Measured<TUnit>(Parcel);

/// <summary>Derives from another closing of the generic: not from the handled one.</summary>
public sealed record MeasuredByName(Guid Parcel) : Measured<string>(Parcel);

public sealed class OnMeasuredInt : IDomainEventHandler<Measured<int>>
{
    public Task<AppResult> HandleAsync(Measured<int> domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}

public sealed class OnMeasuredByName : IDomainEventHandler<MeasuredByName>
{
    public Task<AppResult> HandleAsync(MeasuredByName domainEvent, CancellationToken ct) => Task.FromResult(AppResult.Ok);
}
