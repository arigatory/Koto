namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>Configuration for <see cref="PostgresProcessedMessageStore"/>.</summary>
public sealed class PostgresProcessedMessageStoreOptions
{
    /// <summary>PostgreSQL schema for the deduplication table. Defaults to <c>koto</c>.</summary>
    public string Schema { get; set; } = "koto";

    /// <summary>
    /// Deduplication table name. Defaults to <c>consumed_messages</c>: the table <c>processed_messages</c> of
    /// 0.5.0-preview.9 has another shape and stays for replicas of that version during a rolling deploy.
    /// </summary>
    public string Table { get; set; } = "consumed_messages";

    /// <summary>
    /// When <c>true</c> (default), the schema, table and index are created when the host is starting, in every
    /// environment (<c>CREATE … IF NOT EXISTS</c>). Turned off, nothing creates them: create the table yourself before
    /// the service starts (its DDL is in the remarks of <see cref="PostgresProcessedMessageStore"/>), or every claim fails.
    /// </summary>
    public bool AutoCreateSchema { get; set; } = true;

    /// <summary>
    /// Interval between background cleanup runs that delete entries older than
    /// <see cref="KotoWolverineOptions.IdempotencyWindow"/>. Defaults to 1 hour.
    /// </summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);
}
