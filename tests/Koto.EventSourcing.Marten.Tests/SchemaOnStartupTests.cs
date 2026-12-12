using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Postgres;
using Wolverine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Koto.EventSourcing.Marten.Tests;

/// <summary>Stores a document type the service never registered with Marten.</summary>
public sealed record WriteUnregisteredNote(string Id) : ICommand;

public sealed class WriteUnregisteredNoteHandler(global::Marten.IDocumentSession session) : ICommandHandler<WriteUnregisteredNote>
{
    public Task<AppResult> HandleAsync(WriteUnregisteredNote command, CancellationToken ct = default)
    {
        session.Store(new UnregisteredNote(command.Id));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>
/// Owner's decision 4 of round 3 (review3-runtime I13): outside Development Marten does not change the schema; a
/// service whose database was not migrated stops at start, not at its first request. An application that owns its
/// schema says so with one line: <c>AddKotoMarten(…).ApplyAllDatabaseChangesOnStartup()</c>.
/// </summary>
public sealed class SchemaOnStartupTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public Task InitializeAsync() => _postgres.StartAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private async Task<string> FreshDatabaseAsync()
    {
        var name = "schema_" + Guid.NewGuid().ToString("N")[..8];
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = name }.ConnectionString;
    }

    // The Marten service of MartenWithWolverineTests: Wolverine over Marten, consumers, the application's handlers.
    private static Task<IHost> StartAsync(string environment, string connectionString, bool applyChanges = false) =>
        Host.CreateDefaultBuilder()
            .UseEnvironment(environment)
            .ConfigureServices(services =>
            {
                var marten = services.AddKotoMarten(connectionString);
                if (applyChanges)
                    marten.ApplyAllDatabaseChangesOnStartup();
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(connectionString);
                // The handlers name the event-sourced aggregates whose events Marten registers up front.
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(DepositRequestedConsumer).Assembly);
            })
            .UseWolverine(opts => opts.UseKotoInProcessMessaging(typeof(DepositRequestedConsumer).Assembly))
            .StartAsync();

    private static async Task OpenAccountAsync(IHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(Account.Open());
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
    }

    [Fact]
    public async Task Outside_development_a_database_without_the_schema_stops_the_start()
    {
        var connectionString = await FreshDatabaseAsync();

        var start = () => StartAsync(Environments.Production, connectionString);

        (await start.Should().ThrowAsync<Exception>("the schema is not there and nobody may create it"))
            .Which.Message.Should().Contain("Schema Validation", "Marten names what is missing");
    }

    // Owner's decision of 2026-12-11: the library's tables are created on start in any environment; the domain's are not.
    [Fact]
    public async Task Outside_development_the_library_tables_are_created_on_start_and_the_domain_schema_is_left_alone()
    {
        var connectionString = await FreshDatabaseAsync();

        var start = () => StartAsync(Environments.Production, connectionString);
        await start.Should().ThrowAsync<Exception>("the domain's schema is not migrated");

        var tables = await TablesAsync(connectionString);
        tables.Should().Contain(["wolverine_nodes", "wolverine_incoming_envelopes", "wolverine_outgoing_envelopes", "koto.consumed_messages"]);
        tables.Should().NotContain(t => t.StartsWith("mt_", StringComparison.Ordinal), "Marten's tables are the domain's schema");
    }

    private static async Task<List<string>> TablesAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT CASE WHEN table_schema = 'koto' THEN 'koto.' || table_name ELSE table_name END
            FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
            """, connection);
        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            tables.Add(reader.GetString(0));
        return tables;
    }

    [Fact]
    public async Task An_application_that_owns_its_schema_applies_it_on_start_with_one_line()
    {
        var connectionString = await FreshDatabaseAsync();

        using (var host = await StartAsync(Environments.Production, connectionString, applyChanges: true))
        {
            await OpenAccountAsync(host);
            await host.StopAsync();
        }

        // Migrated once, the database matches: the next start needs nothing.
        using var again = await StartAsync(Environments.Production, connectionString);
        await OpenAccountAsync(again);
        await again.StopAsync();
    }

    [Fact]
    public async Task In_development_the_schema_is_created_on_first_use()
    {
        var connectionString = await FreshDatabaseAsync();

        using var host = await StartAsync(Environments.Development, connectionString);
        await OpenAccountAsync(host);
        await host.StopAsync();
    }

    // review4-runtime 7: the schema applied on start covers the registered types only. A document type registered
    // nowhere used to fail with 42P01 at the first request in production; the commit names it and the line to add.
    [Fact]
    public async Task Outside_development_a_document_type_that_was_not_registered_is_named_at_its_first_commit()
    {
        var connectionString = await FreshDatabaseAsync();
        using var host = await StartAsync(Environments.Production, connectionString, applyChanges: true);
        await using var scope = host.Services.CreateAsyncScope();

        var send = () => scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new WriteUnregisteredNote("n1"));

        (await send.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*opts.Schema.For<UnregisteredNote>()*");
        await host.StopAsync();
    }
}
