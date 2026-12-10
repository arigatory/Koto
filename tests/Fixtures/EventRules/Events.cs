using Koto.Application;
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
