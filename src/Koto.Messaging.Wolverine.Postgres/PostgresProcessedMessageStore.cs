using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Durable PostgreSQL implementation of <see cref="IProcessedMessageStore"/>: one row per <c>(consumer, message_id)</c>.
/// A claim is one <c>INSERT … ON CONFLICT … RETURNING</c>, so of parallel copies on any number of replicas exactly one
/// wins. Completed rows expire after <see cref="KotoWolverineOptions.IdempotencyWindow"/>, abandoned claims after
/// <see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>; background cleanup deletes old rows.
/// </summary>
/// <remarks>
/// <para>
/// Semantics stay at-least-once: completion is written after the consumer's work, outside its transaction. For strict
/// business-level deduplication use a deterministic operation id with a unique constraint in the consumer's own storage.
/// </para>
/// <para>
/// The table (created on first use unless <see cref="PostgresProcessedMessageStoreOptions.AutoCreateSchema"/> is off):
/// <code>
/// CREATE TABLE koto.processed_messages (
///     consumer     text        NOT NULL,
///     message_id   uuid        NOT NULL,
///     claimed_at   timestamptz NOT NULL DEFAULT now(),
///     completed_at timestamptz,
///     PRIMARY KEY (consumer, message_id));
/// CREATE INDEX ix_processed_messages_claimed_at ON koto.processed_messages (claimed_at);
/// </code>
/// The table of 0.5.0-preview.9 and earlier (<c>message_id</c> as the key, <c>processed_at</c>) is dropped and recreated
/// on first use: its rows have no consumer and cannot be attributed.
/// </para>
/// </remarks>
public sealed class PostgresProcessedMessageStore : IProcessedMessageStore
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly PostgresProcessedMessageStoreOptions _options;
    private readonly TimeSpan _window;
    private readonly TimeSpan _claimTimeout;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _schemaReady;

    /// <summary>Initializes the store. The data source is owned by the caller (DI container).</summary>
    public PostgresProcessedMessageStore(
        NpgsqlDataSource dataSource,
        IOptions<PostgresProcessedMessageStoreOptions> storeOptions,
        IOptions<KotoWolverineOptions> wolverineOptions)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(storeOptions);
        ArgumentNullException.ThrowIfNull(wolverineOptions);

        _dataSource = dataSource;
        _options = storeOptions.Value;
        _window = wolverineOptions.Value.IdempotencyWindow;
        _claimTimeout = wolverineOptions.Value.IdempotencyClaimTimeout;
        PostgresIdentifier.Validate(_options.Schema, nameof(_options.Schema));
        PostgresIdentifier.Validate(_options.Table, nameof(_options.Table));
    }

    private string QualifiedTable => $"\"{_options.Schema}\".\"{_options.Table}\"";

    /// <inheritdoc/>
    public async Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumer);
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        // A new row, or an existing one whose claim was abandoned or whose completion left the window.
        var claim = _dataSource.CreateCommand(
            $"""
             INSERT INTO {QualifiedTable} AS p (consumer, message_id, claimed_at, completed_at)
             VALUES ($1, $2, now(), NULL)
             ON CONFLICT (consumer, message_id) DO UPDATE SET claimed_at = now(), completed_at = NULL
             WHERE (p.completed_at IS NULL AND p.claimed_at < now() - $3)
                OR (p.completed_at IS NOT NULL AND p.completed_at < now() - $4)
             RETURNING 1
             """);
        await using (claim.ConfigureAwait(false))
        {
            claim.Parameters.AddWithValue(consumer);
            claim.Parameters.AddWithValue(messageId);
            claim.Parameters.AddWithValue(_claimTimeout);
            claim.Parameters.AddWithValue(_window);
            if (await claim.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
                return MessageClaim.Claimed;
        }

        var state = _dataSource.CreateCommand(
            $"SELECT completed_at IS NOT NULL FROM {QualifiedTable} WHERE consumer = $1 AND message_id = $2");
        await using (state.ConfigureAwait(false))
        {
            state.Parameters.AddWithValue(consumer);
            state.Parameters.AddWithValue(messageId);

            // A row that disappeared in between (a release) counts as in progress: the copy is retried.
            return await state.ExecuteScalarAsync(ct).ConfigureAwait(false) is true
                ? MessageClaim.AlreadyProcessed
                : MessageClaim.InProgress;
        }
    }

    /// <inheritdoc/>
    public async Task CompleteAsync(string consumer, Guid messageId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        var cmd = _dataSource.CreateCommand(
            $"UPDATE {QualifiedTable} SET completed_at = now() WHERE consumer = $1 AND message_id = $2");
        await using var cmdGuard = cmd.ConfigureAwait(false);
        cmd.Parameters.AddWithValue(consumer);
        cmd.Parameters.AddWithValue(messageId);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReleaseAsync(string consumer, Guid messageId, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        var cmd = _dataSource.CreateCommand(
            $"DELETE FROM {QualifiedTable} WHERE consumer = $1 AND message_id = $2 AND completed_at IS NULL");
        await using var cmdGuard = cmd.ConfigureAwait(false);
        cmd.Parameters.AddWithValue(consumer);
        cmd.Parameters.AddWithValue(messageId);

        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes completed entries older than <see cref="KotoWolverineOptions.IdempotencyWindow"/> and claims abandoned
    /// for longer than the window. Called periodically by the background cleanup service; safe to invoke manually.
    /// </summary>
    /// <returns>The number of deleted rows.</returns>
    public async Task<int> DeleteExpiredAsync(CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        var cmd = _dataSource.CreateCommand(
            $"DELETE FROM {QualifiedTable} WHERE claimed_at < now() - $1 AND coalesce(completed_at, claimed_at) < now() - $1");
        await using var cmdGuard = cmd.ConfigureAwait(false);
        cmd.Parameters.AddWithValue(_window);

        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (_schemaReady)
            return;

        await _schemaLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_schemaReady)
                return;

            if (_options.AutoCreateSchema)
                await CreateSchemaAsync(ct).ConfigureAwait(false);

            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private async Task CreateSchemaAsync(CancellationToken ct)
    {
        var connection = await _dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var connectionGuard = connection.ConfigureAwait(false);
        var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var transactionGuard = transaction.ConfigureAwait(false);

        // Replicas start together: the advisory lock makes them create (or migrate) the table one after another.
        var cmd = new NpgsqlCommand(
            $"""
             SELECT pg_advisory_xact_lock(hashtext('koto.processed-messages:{_options.Schema}.{_options.Table}'));
             CREATE SCHEMA IF NOT EXISTS "{_options.Schema}";
             DO $$
             BEGIN
                 -- 0.5.0-preview.9 and earlier: key = message_id only. Rows without a consumer cannot be attributed.
                 IF EXISTS (SELECT 1 FROM information_schema.columns
                            WHERE table_schema = '{_options.Schema}' AND table_name = '{_options.Table}'
                              AND column_name = 'processed_at') THEN
                     DROP TABLE {QualifiedTable};
                 END IF;
             END $$;
             CREATE TABLE IF NOT EXISTS {QualifiedTable} (
                 consumer     text        NOT NULL,
                 message_id   uuid        NOT NULL,
                 claimed_at   timestamptz NOT NULL DEFAULT now(),
                 completed_at timestamptz,
                 PRIMARY KEY (consumer, message_id)
             );
             CREATE INDEX IF NOT EXISTS "ix_{_options.Table}_claimed_at" ON {QualifiedTable} (claimed_at);
             """,
            connection,
            transaction);
        await using (cmd.ConfigureAwait(false))
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}
