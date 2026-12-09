# Koto.Messaging.Wolverine.Postgres

Durable PostgreSQL-backed `IProcessedMessageStore` for [Koto.Messaging.Wolverine](https://www.nuget.org/packages/Koto.Messaging.Wolverine): consumer idempotency that survives service restarts.

## Why

`IntegrationEventConsumerBase<TEvent>` deduplicates events via `IProcessedMessageStore`. The default in-memory store loses its state on restart — with Kafka's at-least-once delivery that means real duplicate processing in production. This package stores the claims of `(consumer, message id)` in PostgreSQL instead; outside the `Development` environment the host does not start without a durable store.

## Usage

```csharp
services.AddKotoWolverine();
services.AddPostgresProcessedMessageStore(
    builder.Configuration.GetConnectionString("db")!);
```

Optional configuration:

```csharp
services.AddPostgresProcessedMessageStore(connectionString, o =>
{
    o.Schema = "koto";                          // default
    o.Table = "processed_messages";             // default
    o.AutoCreateSchema = true;                  // default; disable with external migrations
    o.CleanupInterval = TimeSpan.FromHours(1);  // default
});
```

- The deduplication window comes from `KotoWolverineOptions.IdempotencyWindow` (default 24 h), the lifetime of an abandoned claim from `IdempotencyClaimTimeout` (default 1 min) — the same options the in-memory store uses.
- Schema/table/index are created on first use (`CREATE ... IF NOT EXISTS`); set `AutoCreateSchema = false` to manage them with your migrations:

```sql
CREATE SCHEMA IF NOT EXISTS koto;
CREATE TABLE IF NOT EXISTS koto.processed_messages (
    consumer     text        NOT NULL,
    message_id   uuid        NOT NULL,
    claimed_at   timestamptz NOT NULL DEFAULT now(),
    completed_at timestamptz,
    PRIMARY KEY (consumer, message_id)
);
CREATE INDEX IF NOT EXISTS ix_processed_messages_claimed_at
    ON koto.processed_messages (claimed_at);
```

- Several replicas may start at once: schema creation runs under a Postgres advisory lock.

- A background service deletes entries older than the idempotency window every `CleanupInterval`.
- Call order relative to `AddKotoWolverine` does not matter.

## Semantics

The key is `(consumer, message_id)`: two consumers of one event in one service are independent. A claim is one
`INSERT … ON CONFLICT … RETURNING`: of parallel copies on any number of replicas exactly one runs `ConsumeAsync`, the
others are retried (`MessageInProgressException`). A failed `ConsumeAsync` releases the claim, so the retry runs again.

Delivery stays **at-least-once**: the completion is written *after* your `ConsumeAsync`, outside a shared transaction.
A crash in between leaves a claim that expires after `IdempotencyClaimTimeout`, and the event is processed again. For strict business-level deduplication use a deterministic operation id with a unique constraint in the consumer's own storage (see the Koto ledger patterns).

## Upgrading from 0.5.0-preview.9

The table of 0.5.0-preview.9 (`message_id` as the key, `processed_at`) is **dropped and recreated** on first use when
`AutoCreateSchema` is on: its rows have no consumer and cannot be attributed. A copy of an event that was processed
before the upgrade and is redelivered during the first `IdempotencyWindow` after it (for example by the rebalance of
the deploy itself) is processed once more; deploy when the consumers have caught up. With `AutoCreateSchema = false`
drop the old table and create the one above in your migration.

## Durable outbox defaults

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoKafka(kafka, "my-service", partitions: 12, typeof(SomeHandler).Assembly)   // group and partitions are required
        .PublishIntegrationEvents(typeof(OrderPlacedV1).Assembly)
        .UseKotoDurableOutbox(connectionString); // envelopes in Postgres + EF transactions + domain event scraping
});
```

## License

MIT
