using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Parcels;
using Wolverine;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Startup;

/// <summary>
/// Owner's decision of 2026-12-11: the library's own tables (Wolverine's and koto.consumed_messages) are the same in
/// every service and do not depend on its domain, so they are created when the host starts, in any environment, and
/// never during a request; only the domain's schema belongs to migrations.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class LibraryTablesOnStartTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    [Fact]
    public async Task An_ef_core_service_in_production_has_the_library_tables_right_after_the_start()
    {
        var connectionString = await postgres.CreateDatabaseAsync("lib_" + Guid.NewGuid().ToString("N")[..8]);

        using var host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Production)
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(connectionString);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(ParcelAnnouncedHandler).Assembly);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(connectionString));
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(connectionString);
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ShipParcelCommandHandler).Assembly);
            })
            .StartAsync();

        var tables = await TablesAsync(connectionString);
        tables.Should().Contain(["wolverine_nodes", "wolverine_incoming_envelopes", "wolverine_outgoing_envelopes"]);
        tables.Should().Contain("koto.consumed_messages", "the store creates its table on start, not on the first claim");
        tables.Should().NotContain("Parcels", "the domain's schema belongs to migrations");
        await host.StopAsync();
    }

    /// <summary>Every table of the database, as <c>name</c> or, for Koto's own schema, <c>koto.name</c>.</summary>
    internal static async Task<List<string>> TablesAsync(string connectionString)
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
}
