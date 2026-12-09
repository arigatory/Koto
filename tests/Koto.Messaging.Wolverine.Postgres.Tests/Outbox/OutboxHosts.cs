using Koto.Application;
using Koto.Infrastructure.EFCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Wolverine;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

/// <summary>
/// One Postgres container, one database per host: the two Wolverine nodes must not share envelope tables,
/// or one would recover the other's messages.
/// </summary>
public sealed class OutboxPostgres : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public Task InitializeAsync() => _postgres.StartAsync();

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    public async Task<string> CreateDatabaseAsync(string name)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await command.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

/// <summary>A parcel service host configured as the Koto docs show it.</summary>
public static class OutboxHost
{
    public static async Task<IHost> StartAsync(string connectionString, Action<WolverineOptions>? extra = null)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(connectionString);
                opts.UseKotoInProcessMessaging(typeof(ParcelShippedHandler).Assembly);
                extra?.Invoke(opts);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(connectionString));
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true); // a test host: no consumers to deduplicate
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ShipParcelCommandHandler).Assembly);
            })
            .StartAsync();

        await using var scope = host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ParcelDb>().Database;
        // Wolverine has already created its tables, so EnsureCreated would skip the model's.
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
        return host;
    }

    public static async Task<long> CountParcelsAsync(string connectionString, string label)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT count(*) FROM "Parcels" WHERE "Label" = $1""", connection);
        command.Parameters.AddWithValue(label);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public static async Task<AppResult> SendAsync(IHost host, ICommand command)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }
}
