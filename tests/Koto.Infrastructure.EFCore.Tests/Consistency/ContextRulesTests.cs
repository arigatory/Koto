using System.Linq.Expressions;
using AwesomeAssertions;
using Koto.Domain;
using Koto.Infrastructure.EFCore.ValueConverters;
using Microsoft.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

// --- An aggregate whose child collection EF would not load by itself ---

public sealed record ShelfId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed class Book : Entity<Guid>
{
    private Book() { }
}

public sealed class Shelf : AggregateRoot<ShelfId>
{
    private Shelf() { }

    public List<Book> Books { get; } = [];
}

public sealed class ForgetfulDb(DbContextOptions<ForgetfulDb> options) : KotoDbContext(options)
{
    public DbSet<Shelf> Shelves => Set<Shelf>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Shelf>().HasKey(s => s.Id);
        modelBuilder.Entity<Shelf>().HasMany(s => s.Books).WithOne();     // no AutoInclude
        modelBuilder.Entity<Book>().HasKey(b => b.Id);
    }
}

/// <summary>Rules a <see cref="KotoDbContext"/> enforces without a database: none of these tests opens a connection.</summary>
public sealed class ContextRulesTests
{
    private const string NeverOpened = "Host=localhost;Database=koto_never_opened;Username=u;Password=p";

    private static ParcelDbContext Parcels() =>
        new(new DbContextOptionsBuilder<ParcelDbContext>().UseNpgsql(NeverOpened).Options);

    // runtime I2: a direct save used to clear the events and lose them.
    [Fact]
    public async Task A_direct_SaveChangesAsync_refuses_to_drop_domain_events()
    {
        await using var db = Parcels();
        var parcel = Parcel.Ship();
        db.Parcels.Add(parcel);

        var act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(ParcelShippedDomainEvent)}*")
            .WithMessage("*IUnitOfWork*");
        parcel.DomainEvents.Should().ContainSingle();
    }

    [Fact]
    public void A_direct_SaveChanges_refuses_too()
    {
        using var db = Parcels();
        db.Parcels.Add(Parcel.Ship());

        var act = () => db.SaveChanges();

        act.Should().Throw<InvalidOperationException>().WithMessage("*IUnitOfWork*");
    }

    // runtime I3: GetByIdAsync used to return the shelf without its books.
    [Fact]
    public void A_child_collection_that_would_not_be_loaded_stops_the_model()
    {
        using var db = new ForgetfulDb(new DbContextOptionsBuilder<ForgetfulDb>().UseNpgsql(NeverOpened).Options);

        var act = () => db.Model;

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Shelf.Books*")
            .WithMessage("*AutoInclude()*");
    }

    // runtime M5: the unit of work does not hold a connection while the handler runs.
    [Fact]
    public async Task Beginning_a_unit_of_work_opens_no_connection()
    {
        await using var db = Parcels();
        var unitOfWork = new EfCoreUnitOfWork<ParcelDbContext>(db, outboxes: []);

        await unitOfWork.BeginTransactionAsync();       // the database is unreachable: nothing may be sent

        unitOfWork.HasActiveTransaction.Should().BeTrue();
        db.Database.CurrentTransaction.Should().BeNull();
    }

    [Fact]
    public async Task A_rollback_forgets_the_changes_the_handler_made()
    {
        await using var db = Parcels();
        var unitOfWork = new EfCoreUnitOfWork<ParcelDbContext>(db, outboxes: []);
        await unitOfWork.BeginTransactionAsync();
        db.Parcels.Add(Parcel.Ship());

        await unitOfWork.RollbackAsync();

        unitOfWork.HasActiveTransaction.Should().BeFalse();
        db.ChangeTracker.Entries().Should().BeEmpty();
    }

    // runtime M1: the converter used Activator.CreateInstance for every value it read.
    [Fact]
    public void The_id_converter_calls_the_constructor_directly()
    {
        var converter = new StronglyTypedIdValueConverter<ParcelId, Guid>();

        converter.ConvertFromProviderExpression.Body.Should().BeAssignableTo<NewExpression>();
        var raw = Guid.NewGuid();
        ((ParcelId)converter.ConvertFromProvider(raw)!).Value.Should().Be(raw);
    }

    [Fact]
    public void Reading_an_id_allocates_only_the_id()
    {
        var fromProvider = new StronglyTypedIdValueConverter<ParcelId, Guid>().ConvertFromProviderExpression.Compile();
        var raw = Guid.NewGuid();
        for (var i = 0; i < 1_000; i++) _ = fromProvider(raw);        // warm up

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) _ = fromProvider(raw);
        var perCall = (GC.GetAllocatedBytesForCurrentThread() - before) / 10_000.0;

        var direct = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10_000; i++) _ = new ParcelId(raw);
        var perConstructor = (GC.GetAllocatedBytesForCurrentThread() - direct) / 10_000.0;

        perCall.Should().BeLessThanOrEqualTo(perConstructor);   // Activator: 320 B against 32 B (runtime M1)
    }
}
