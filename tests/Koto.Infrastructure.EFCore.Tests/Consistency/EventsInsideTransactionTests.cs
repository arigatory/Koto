using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

/// <summary>
/// A save inside a transaction someone else commits keeps the domain events only for a Wolverine that scrapes them
/// (its transactional middleware saves before it scrapes). Without scraping nobody would publish them, so it refuses.
/// </summary>
public sealed class EventsInsideTransactionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public EventsInsideTransactionTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private CrateDb NewDb(IServiceProvider applicationServices)
    {
        var db = new CrateDb(new DbContextOptionsBuilder<CrateDb>()
            .UseSqlite(_connection)
            .UseApplicationServiceProvider(applicationServices)
            .Options);
        db.Database.EnsureCreated();
        return db;
    }

    [Fact]
    public async Task Without_scraping_a_save_inside_a_transaction_refuses_to_keep_events_nobody_publishes()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var db = NewDb(services);
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Crates.Add(Crate.Seal(CrateId.New(), "x"));

        var act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*IUnitOfWork*");
    }

    [Fact]
    public async Task With_scraping_a_save_inside_a_transaction_keeps_the_events_for_the_commit()
    {
        await using var services = new ServiceCollection()
            .AddSingleton<IDomainEventScraper>(new DomainEventScraper<IHasDomainEvents, IDomainEvent>(e => e.DomainEvents))
            .BuildServiceProvider();
        await using var db = NewDb(services);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var crate = Crate.Seal(CrateId.New(), "x");
        db.Crates.Add(crate);

        await db.SaveChangesAsync();

        crate.DomainEvents.Should().ContainSingle();
    }
}
