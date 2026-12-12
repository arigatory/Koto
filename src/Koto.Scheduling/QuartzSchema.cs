using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Koto.Scheduling;

/// <summary>
/// Creates the Quartz job store tables in PostgreSQL before the scheduler starts. The script uses
/// <c>IF NOT EXISTS</c> and runs under an advisory lock, so replicas starting together do not race.
/// </summary>
internal sealed class QuartzSchema(string connectionString) : IHostedLifecycleService
{
    // Any constant shared by all replicas; "qrtz" in ASCII.
    private const long LockKey = 0x7172747A;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        using (var lockCommand = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({LockKey})", connection, transaction))
            await lockCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        using (var create = new NpgsqlCommand(await ScriptAsync().ConfigureAwait(false), connection, transaction))
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> ScriptAsync()
    {
        using var stream = typeof(QuartzSchema).Assembly.GetManifestResourceStream("Koto.Scheduling.Schema.quartz-postgres.sql")
            ?? throw new InvalidOperationException("The Quartz schema script is missing from Koto.Scheduling.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
