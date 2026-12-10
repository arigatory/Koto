using System.Data.Common;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Runtime;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Durable PostgreSQL implementation of <see cref="IProcessedMessageStore"/>: one row per <c>(consumer, message_id)</c>.
/// A claim is one <c>INSERT … ON CONFLICT … RETURNING</c>, so of parallel copies on any number of replicas exactly one
/// wins. Completed rows expire after <see cref="KotoWolverineOptions.IdempotencyWindow"/>, abandoned claims after
/// <see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>; background cleanup deletes old rows.
/// </summary>
/// <remarks>
/// <para>
/// The mark "processed" goes into the consumer's own transaction when Wolverine holds one around the handler over EF Core
/// (<c>AutoApplyTransactions()</c>, <c>[Transactional]</c>) and it is a connection to this store's database
/// (<see cref="TransactionOf"/>): the work and the mark commit together (ADR-037). A Marten session, another database
/// or no transaction at all: the mark is written after the work, at least once.
/// </para>
/// <para>
/// The table (created on first use unless <see cref="PostgresProcessedMessageStoreOptions.AutoCreateSchema"/> is off):
/// <code>
/// CREATE TABLE koto.consumed_messages (
///     consumer     text        NOT NULL,
///     message_id   uuid        NOT NULL,
///     holder       uuid,
///     claimed_at   timestamptz NOT NULL DEFAULT now(),
///     completed_at timestamptz,
///     PRIMARY KEY (consumer, message_id));
/// CREATE INDEX ix_consumed_messages_claimed_at ON koto.consumed_messages (claimed_at);
/// </code>
/// The table of 0.5.0-preview.9 and earlier (<c>koto.processed_messages</c>, keyed by <c>message_id</c>) is left as it
/// is, so replicas of the old version keep working during a rolling deploy; drop it once they are gone. A table with
/// the old shape under the configured name stops the store with an explanation instead of being dropped.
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
    public TimeSpan ClaimTimeout => _claimTimeout;

    /// <inheritdoc/>
    public async Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumer);
        await EnsureSchemaAsync(ct).ConfigureAwait(false);

        // A new row, or an existing one left by an earlier attempt of the same copy, abandoned past its timeout, or
        // completed longer ago than the window.
        var claim = _dataSource.CreateCommand(
            $"""
             INSERT INTO {QualifiedTable} AS p (consumer, message_id, holder, claimed_at, completed_at)
             VALUES ($1, $2, $3, now(), NULL)
             ON CONFLICT (consumer, message_id) DO UPDATE SET holder = $3, claimed_at = now(), completed_at = NULL
             WHERE (p.completed_at IS NULL AND (p.holder = $3 OR p.claimed_at < now() - $4))
                OR (p.completed_at IS NOT NULL AND p.completed_at < now() - $5)
             RETURNING 1
             """);
        await using (claim.ConfigureAwait(false))
        {
            claim.Parameters.AddWithValue(consumer);
            claim.Parameters.AddWithValue(messageId);
            claim.Parameters.AddWithValue(holder);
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

            // A row that disappeared in between (a release) counts as in progress: the copy tries again.
            return await state.ExecuteScalarAsync(ct).ConfigureAwait(false) is true
                ? MessageClaim.AlreadyProcessed
                : MessageClaim.InProgress;
        }
    }

    /// <inheritdoc/>
    public async Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(
            $"UPDATE {QualifiedTable} SET claimed_at = now() WHERE consumer = $1 AND message_id = $2 AND holder = $3 AND completed_at IS NULL",
            consumer, messageId, holder, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The transaction Wolverine's EF Core middleware holds around the handler, when it is open on this store's
    /// database. A Marten session is not joined: its transaction opens only when Wolverine saves it.
    /// </remarks>
    public DbTransaction? TransactionOf(IMessageContext context) =>
        (context as MessageContext)?.Transaction is EfCoreEnvelopeTransaction { DbContext: var dbContext }
        && dbContext.Database.CurrentTransaction?.GetDbTransaction() is NpgsqlTransaction { Connection: { } connection } transaction
        && IsThisDatabase(connection)
            ? transaction
            : null;

    /// <inheritdoc/>
    public async Task<bool> TryCompleteInTransactionAsync(
        string consumer, Guid messageId, Guid holder, DbTransaction transaction, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsqlTransaction || !IsThisDatabase(connection))
            return false;

        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        var cmd = new NpgsqlCommand(
            $"UPDATE {QualifiedTable} SET completed_at = now() WHERE consumer = $1 AND message_id = $2 AND holder = $3 AND completed_at IS NULL",
            connection,
            npgsqlTransaction);
        await using (cmd.ConfigureAwait(false))
        {
            cmd.Parameters.AddWithValue(consumer);
            cmd.Parameters.AddWithValue(messageId);
            cmd.Parameters.AddWithValue(holder);
            if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
                return true;
        }

        throw new InvalidOperationException(
            $"Koto: the claim of {consumer} on message {messageId} was taken over by another copy while this one worked " +
            "(it outlived IdempotencyClaimTimeout without a renewal). This copy's transaction must not commit; Wolverine " +
            "retries the message and finds it processed or claims it again.");
    }

    /// <inheritdoc/>
    public async Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(
            $"UPDATE {QualifiedTable} SET completed_at = now() WHERE consumer = $1 AND message_id = $2 AND holder = $3 AND completed_at IS NULL",
            consumer, messageId, holder, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        await EnsureSchemaAsync(ct).ConfigureAwait(false);
        await ExecuteAsync(
            $"DELETE FROM {QualifiedTable} WHERE consumer = $1 AND message_id = $2 AND holder = $3 AND completed_at IS NULL",
            consumer, messageId, holder, ct).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(string sql, string consumer, Guid messageId, Guid holder, CancellationToken ct)
    {
        var cmd = _dataSource.CreateCommand(sql);
        await using var cmdGuard = cmd.ConfigureAwait(false);
        cmd.Parameters.AddWithValue(consumer);
        cmd.Parameters.AddWithValue(messageId);
        cmd.Parameters.AddWithValue(holder);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    // The consumer's connection reaches the same database as the store: same host, port and database name.
    private bool IsThisDatabase(NpgsqlConnection connection)
    {
        var store = new NpgsqlConnectionStringBuilder(_dataSource.ConnectionString);
        return string.Equals(store.Host, connection.Host, StringComparison.OrdinalIgnoreCase)
            && store.Port == connection.Port
            && string.Equals(store.Database ?? store.Username, connection.Database, StringComparison.Ordinal);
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
                 -- 0.5.0-preview.9 and earlier: key = message_id only. Old replicas may still use it, so it is not dropped.
                 IF EXISTS (SELECT 1 FROM information_schema.columns
                            WHERE table_schema = '{_options.Schema}' AND table_name = '{_options.Table}'
                              AND column_name = 'processed_at') THEN
                     RAISE EXCEPTION 'Koto: {_options.Schema}.{_options.Table} has the shape of Koto 0.5.0-preview.9 (message_id, processed_at). Replicas of that version may still use it, so Koto does not change it. Leave PostgresProcessedMessageStoreOptions.Table at its default (consumed_messages) or name a new table; drop the old one once no old replica runs.';
                 END IF;
             END $$;
             CREATE TABLE IF NOT EXISTS {QualifiedTable} (
                 consumer     text        NOT NULL,
                 message_id   uuid        NOT NULL,
                 holder       uuid,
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
