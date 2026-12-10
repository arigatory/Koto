using Koto.Domain;
using Microsoft.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore.Tests;

// A parcel that raises a domain event when shipped: the model of the tests that need no database.

public sealed record ParcelId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static ParcelId New() => new(Guid.NewGuid());
}

public sealed record ParcelShippedDomainEvent(ParcelId ParcelId) : DomainEvent;

public sealed class Parcel : AggregateRoot<ParcelId>
{
    private Parcel()
    {
    }

    public static Parcel Ship()
    {
        var parcel = new Parcel { Id = ParcelId.New() };
        parcel.AddDomainEvent(new ParcelShippedDomainEvent(parcel.Id));
        return parcel;
    }
}

public sealed class ParcelDbContext(DbContextOptions<ParcelDbContext> options) : KotoDbContext(options)
{
    public DbSet<Parcel> Parcels => Set<Parcel>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Parcel>().HasKey(p => p.Id);
    }
}
