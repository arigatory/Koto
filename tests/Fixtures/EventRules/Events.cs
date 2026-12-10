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
