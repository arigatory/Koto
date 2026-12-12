using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

public sealed record CrateId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static CrateId New() => new(Guid.NewGuid());
}

public sealed record CrateSealedDomainEvent(CrateId CrateId) : DomainEvent;

public sealed class Crate : AggregateRoot<CrateId>
{
    private Crate() { }

    public string Label { get; private set; } = string.Empty;

    public static Crate Seal(CrateId id, string label)
    {
        var crate = new Crate { Id = id, Label = label };
        crate.AddDomainEvent(new CrateSealedDomainEvent(id));
        return crate;
    }
}

public sealed class CrateDb(DbContextOptions<CrateDb> options) : KotoDbContext(options)
{
    public DbSet<Crate> Crates => Set<Crate>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Crate>(b =>
        {
            b.ToTable("crates");
            b.HasKey(c => c.Id);
            b.Property(c => c.Label).HasColumnName("label");
        });
}

public sealed record CrateAnnounced : IntegrationEvent
{
    public const string Topic = "crates.crate-announced";

    public Guid CrateId { get; init; }
}

public static class CrateAnnouncedHandler
{
    public static readonly ConcurrentDictionary<Guid, int> Deliveries = new();

    public static void Handle(CrateAnnounced announced) => Deliveries.AddOrUpdate(announced.CrateId, 1, (_, n) => n + 1);
}

/// <summary>The domain event handler of the crate: tells other services, with the commit of the command.</summary>
public sealed class AnnounceTheCrate(IUnitOfWork unitOfWork) : IDomainEventHandler<CrateSealedDomainEvent>
{
    public Task<AppResult> HandleAsync(CrateSealedDomainEvent sealedCrate, CancellationToken ct)
    {
        ((IIntegrationEventOutbox)unitOfWork).Enqueue(
            new CrateAnnounced { CrateId = sealedCrate.CrateId.Value, OccurredAt = DateTimeOffset.UnixEpoch });
        return Task.FromResult(AppResult.Ok);
    }
}

public sealed record SealCrate(CrateId Id, string Label) : ICommand;

/// <summary>Seals a crate and publishes an event of a contracts assembly nobody routed.</summary>
public sealed record SealAndIssueReceipt(CrateId Id) : ICommand;

public sealed class SealAndIssueReceiptHandler(IRepository<Crate, CrateId> crates, IUnitOfWork unitOfWork)
    : ICommandHandler<SealAndIssueReceipt>
{
    public Task<AppResult> HandleAsync(SealAndIssueReceipt command, CancellationToken ct = default)
    {
        crates.Add(Crate.Seal(command.Id, "receipt"));
        ((IIntegrationEventOutbox)unitOfWork).Enqueue(new ForgottenContracts.ReceiptIssuedV1 { OccurredAt = DateTimeOffset.UnixEpoch });
        return Task.FromResult(AppResult.Ok);
    }
}

public sealed class SealCrateHandler(IRepository<Crate, CrateId> crates) : ICommandHandler<SealCrate>
{
    public Task<AppResult> HandleAsync(SealCrate command, CancellationToken ct = default)
    {
        crates.Add(Crate.Seal(command.Id, command.Label));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>
/// A service that runs Wolverine with its EF Core outbox next to Koto: the unit of work is the only thing that commits
/// (ADR-042), and the integration events of a command leave with its commit.
/// </summary>
public sealed class WolverineHostTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.IncludeAssembly(typeof(CrateAnnouncedHandler).Assembly);
                opts.PersistMessagesWithPostgresql(_postgres.GetConnectionString());
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.UseEntityFrameworkCoreTransactions();
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<CrateDb>(o => o.UseNpgsql(_postgres.GetConnectionString()));
                services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
                services.AddTransient<ICommandHandler<SealCrate>, SealCrateHandler>();
                services.AddTransient<ICommandHandler<SealAndIssueReceipt>, SealAndIssueReceiptHandler>();
                services.AddTransient<IDomainEventHandler<CrateSealedDomainEvent>, AnnounceTheCrate>();
            })
            .StartAsync();

        await using var scope = _host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CrateDb>().Database;
        var creator = (Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator)
            Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
                .GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>(database);
        await creator.CreateTablesAsync();

        // A check that only COMMIT runs: the error comes from the database at the very end (runtime I1).
        await database.ExecuteSqlRawAsync("""
            CREATE FUNCTION refuse_exploding_crates() RETURNS trigger AS $$
            BEGIN
                IF NEW.label = 'explode' THEN
                    RAISE EXCEPTION 'crate refused at commit' USING ERRCODE = 'P0001';
                END IF;
                RETURN NEW;
            END $$ LANGUAGE plpgsql;
            CREATE CONSTRAINT TRIGGER refuse_exploding_crates AFTER INSERT ON crates
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION refuse_exploding_crates();
            """);
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _postgres.DisposeAsync();
    }

    private async Task<bool> CrateExists(CrateId id)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CrateDb>().Crates.AnyAsync(c => c.Id == id);
    }

    [Fact]
    public void KotoDbContext_is_not_registered_as_a_second_DbContext()
    {
        var services = new ServiceCollection();
        services.AddKotoEFCore<CrateDb>(o => o.UseNpgsql("Host=localhost"));

        services.Should().NotContain(d => typeof(DbContext).IsAssignableFrom(d.ServiceType) && d.ServiceType != typeof(CrateDb));
    }

    [Fact]
    public async Task A_command_through_the_pipeline_saves_and_publishes()
    {
        var id = CrateId.New();
        await using var scope = _host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new SealCrate(id, "fine"));

        result.IsSuccess.Should().BeTrue();
        (await CrateExists(id)).Should().BeTrue();
        await Testing.Integration.Eventually.AssertAsync(
            () => Task.FromResult(CrateAnnouncedHandler.Deliveries.ContainsKey(id.Value)), TimeSpan.FromSeconds(20), "CrateAnnounced delivered");
        await Task.Delay(TimeSpan.FromSeconds(1));
        CrateAnnouncedHandler.Deliveries[id.Value].Should().Be(1);
    }

    [Fact]
    public async Task A_failure_at_COMMIT_reaches_the_caller_with_the_database_error()
    {
        var id = CrateId.New();
        await using var scope = _host.Services.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new SealCrate(id, "explode"));

        var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
        var chain = new List<Exception>();
        for (Exception? e = thrown; e is not null; e = e.InnerException) chain.Add(e);
        chain.OfType<PostgresException>().Should().ContainSingle()
            .Which.MessageText.Should().Be("crate refused at commit");
        (await CrateExists(id)).Should().BeFalse();
        await Task.Delay(500);
        CrateAnnouncedHandler.Deliveries.Should().NotContainKey(id.Value);
    }

    // Owner's decision 4 of round 4: Wolverine's publish drops a message without a route in silence. The commit sends,
    // so an event nobody receives rolls the command back with an exception that says what to do.
    [Fact]
    public async Task An_integration_event_without_a_route_rolls_the_command_back_and_says_what_to_do()
    {
        var id = CrateId.New();
        await using var scope = _host.Services.CreateAsyncScope();

        var act = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new SealAndIssueReceipt(id));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*ReceiptIssuedV1 has no route*")
            .WithMessage("*PublishIntegrationEvents(typeof(ReceiptIssuedV1).Assembly)*")
            .WithInnerException<Wolverine.Runtime.Routing.IndeterminateRoutesException>();
        (await CrateExists(id)).Should().BeFalse();
    }
}
