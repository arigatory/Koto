using Npgsql;
using Testcontainers.PostgreSql;

namespace Koto.Tests.Shared;

/// <summary>
/// One Postgres container for the whole test assembly, a database of its own for every test or fixture that asks.
/// Starting a container costs seconds, creating a database tens of milliseconds; the isolation is the same, since
/// nothing a test writes is visible from another database. The container goes away with the test process (Ryuk, and
/// the handler below when the process ends normally).
/// </summary>
internal static class TestPostgres
{
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    private static async Task<PostgreSqlContainer> StartAsync()
    {
        TestDocker.Required("Postgres");
        var container = await ContainerStart.RunAsync("Postgres", () => new PostgreSqlBuilder("postgres:17-alpine")
            // Many databases, many pools, parallel test classes: the default 100 connections were per container before.
            // fsync and synchronous_commit only decide whether a crash of the Postgres server loses the last commits;
            // no test crashes the server, so the answers the tests see are the same.
            .WithCommand("-c", "max_connections=500", "-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off")
            .Build());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => container.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return container;
    }

    /// <summary>The start of the container, shared by everyone who asks.</summary>
    public static Task StartedAsync() => Container.Value;

    /// <summary>Creates an empty database and returns its connection string.</summary>
    public static async Task<string> CreateDatabaseAsync(string? name = null)
    {
        var container = await Container.Value;
        name ??= "t_" + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(container.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

internal sealed partial class DockerTestCase
{
    static partial void StartSharedContainer(ref Task? start) => start = TestPostgres.StartedAsync();
}
