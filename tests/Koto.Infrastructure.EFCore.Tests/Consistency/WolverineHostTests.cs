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

public static class CrateSealedHandler
{
    public static readonly ConcurrentDictionary<CrateId, int> Deliveries = new();

    public static void Handle(CrateSealedDomainEvent @event) => Deliveries.AddOrUpdate(@event.CrateId, 1, (_, n) => n + 1);
}

/// <summary>A Wolverine handler in its own style: it changes the aggregate and lets Wolverine save.</summary>
public sealed record SealCrateMessage(CrateId Id);

public static class SealCrateMessageHandler
{
    public static void Handle(SealCrateMessage message, IRepository<Crate, CrateId> crates) =>
        crates.Add(Crate.Seal(message.Id, "by wolverine"));
}

/// <summary>A Wolverine handler under AutoApplyTransactions that runs a Koto command (ADR-035: the command joins).</summary>
public sealed record SealCrateThroughTheDispatcher(CrateId Id, string Label);

public static class SealCrateThroughTheDispatcherHandler
{
    public static async Task Handle(SealCrateThroughTheDispatcher message, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        var result = await dispatcher.SendAsync(new SealCrate(message.Id, message.Label), ct);
        if (result.IsFailure)
            throw new InvalidOperationException(result.FirstError.Code);
    }
}

public sealed record SealCrate(CrateId Id, string Label) : ICommand;

public sealed class SealCrateHandler(IRepository<Crate, CrateId> crates) : ICommandHandler<SealCrate>
{
    public Task<AppResult> HandleAsync(SealCrate command, CancellationToken ct = default)
    {
        crates.Add(Crate.Seal(command.Id, command.Label));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>A service that runs Wolverine with its standard EF Core policies next to Koto.</summary>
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
                opts.Discovery.IncludeAssembly(typeof(SealCrateMessageHandler).Assembly);
                opts.PersistMessagesWithPostgresql(_postgres.GetConnectionString());
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.UseEntityFrameworkCoreTransactions();
                // runtime I4: Wolverine's standard policy refused to start next to AddKotoEFCore.
                opts.Policies.AutoApplyTransactions();
                opts.CodeGeneration.AlwaysUseServiceLocationFor<ICqrsDispatcher>();
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<CrateDb>(o => o.UseNpgsql(_postgres.GetConnectionString()));
                services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
                services.AddTransient<ICommandHandler<SealCrate>, SealCrateHandler>();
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
    public async Task A_wolverine_handler_under_AutoApplyTransactions_saves_the_aggregate_and_publishes_its_event()
    {
        var id = CrateId.New();

        await _host.InvokeAsync(new SealCrateMessage(id));

        (await CrateExists(id)).Should().BeTrue();
        await Testing.Integration.Eventually.AssertAsync(
            () => Task.FromResult(CrateSealedHandler.Deliveries.ContainsKey(id)), TimeSpan.FromSeconds(20), "CrateSealed delivered");
    }

    [Fact]
    public async Task A_command_dispatched_inside_a_wolverine_transaction_joins_it_and_its_event_leaves_once()
    {
        var id = CrateId.New();

        await _host.InvokeAsync(new SealCrateThroughTheDispatcher(id, "joined"));

        (await CrateExists(id)).Should().BeTrue();
        await Testing.Integration.Eventually.AssertAsync(
            () => Task.FromResult(CrateSealedHandler.Deliveries.ContainsKey(id)), TimeSpan.FromSeconds(20), "CrateSealed delivered");
        await Task.Delay(TimeSpan.FromSeconds(2));
        CrateSealedHandler.Deliveries[id].Should().Be(1);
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
            () => Task.FromResult(CrateSealedHandler.Deliveries.ContainsKey(id)), TimeSpan.FromSeconds(20), "CrateSealed delivered");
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
        CrateSealedHandler.Deliveries.Should().NotContainKey(id);
    }
}
