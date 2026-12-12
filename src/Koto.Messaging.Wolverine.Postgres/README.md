# Koto.Messaging.Wolverine.Postgres

Durable PostgreSQL-backed `IProcessedMessageStore` for [Koto.Messaging.Wolverine](https://www.nuget.org/packages/Koto.Messaging.Wolverine): consumer idempotency that survives service restarts.

## Why

`IntegrationEventConsumerBase<TEvent>` deduplicates events via `IProcessedMessageStore`. The default in-memory store loses its state on restart — with Kafka's at-least-once delivery that means real duplicate processing in production. This package stores the claims of `(consumer, message id)` in PostgreSQL instead, and marks an event consumed in the transaction of the consumer's command; outside the `Development` environment a service with consumers does not start without a durable store.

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
    o.Table = "consumed_messages";              // default
    o.AutoCreateSchema = true;                  // default; disable with external migrations
    o.CleanupInterval = TimeSpan.FromHours(1);  // default
});
```

- The deduplication window comes from `KotoWolverineOptions.IdempotencyWindow` (default 24 h), the lifetime of an abandoned claim from `IdempotencyClaimTimeout` (default 1 min) — the same options the in-memory store uses.
- Schema/table/index are created when the service starts (`CREATE ... IF NOT EXISTS`); set `AutoCreateSchema = false` to manage them with your migrations:

```sql
CREATE SCHEMA IF NOT EXISTS koto;
CREATE TABLE IF NOT EXISTS koto.consumed_messages (
    consumer     text        NOT NULL,
    message_id   uuid        NOT NULL,
    holder       uuid,
    claimed_at   timestamptz NOT NULL DEFAULT now(),
    completed_at timestamptz,
    PRIMARY KEY (consumer, message_id)
);
CREATE INDEX IF NOT EXISTS ix_consumed_messages_claimed_at
    ON koto.consumed_messages (claimed_at);
```

- Several replicas may start at once: schema creation runs under a Postgres advisory lock.

- A background service deletes entries older than the idempotency window every `CleanupInterval`.
- Call order relative to `AddKotoWolverine` does not matter.

## Semantics

The key is `(consumer, message_id)`: two consumers of one event in one service are independent. A claim is one
`INSERT … ON CONFLICT … RETURNING`: of parallel copies on any number of replicas exactly one sends its command, the
others wait for it and are skipped. An exception releases the claim, so the retry runs again.

**Exactly once with the work.** The mark "consumed" is an `UPDATE` in the transaction of the consumer's command (EF Core
or Marten), right before it commits (ADR-042): the work and the mark commit together; if the commit fails, both roll back
and Wolverine's retry processes the event again. The claim is written through this store's connection and the mark
through the command's, so the table must be in the command's database (the connection strings may be spelled
differently). A mark that finds no claim of its copy there — another copy took it over, or the store points at another
database — stops the commit. Work outside the database (a call to another service) is still at least once.

## Upgrading from 0.5.0-preview.9

The store now uses the table `koto.consumed_messages`. The table of 0.5.0-preview.9 (`koto.processed_messages`,
`message_id` as the key, `processed_at`) is **left as it is**: replicas of the old version keep using it during a
rolling deploy and do not fail. The two tables do not share state, so a copy processed by an old replica and
redelivered to a new one within the `IdempotencyWindow` is processed once more; deploy when the consumers have caught up.
Drop `koto.processed_messages` once no old replica runs. A table with the old shape under the configured name stops the
store with an explanation; it is never dropped. With `AutoCreateSchema = false` create the table above in your migration.

`UseKotoDurableOutbox` carries only integration events: domain events are handled inside the commit (ADR-040), and the
domain event routes check is gone. Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Durable outbox (EF Core services)

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(connectionString);            // envelopes in Postgres + EF Core transactions
    opts.UseKotoKafka(kafka, "my-service", partitions: 12, typeof(SomeHandler).Assembly)   // group and partitions are required
        .PublishIntegrationEvents(typeof(OrderPlacedV1).Assembly);
    // a worker without Kafka: opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly);
});
builder.Services.AddKotoEFCore<ShopDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddKotoWolverine();
```

(A Marten service does not call `UseKotoDurableOutbox`: `AddKotoMarten` keeps Wolverine's envelopes in Marten.)

What it guarantees:

- **Integration events** published through `IIntegrationEventPublisher` (from a command handler or a domain event
  handler) are written into the outbox in the transaction of `IUnitOfWork.CommitAsync` and sent after the commit;
  a rollback drops them: other services never hear about a command that failed.
- **Domain events** do not go through the outbox: their handlers run inside the commit (ADR-040).

### Where Wolverine keeps its tables

In the schema `wolverine` of the same database (`opts.Durability.MessageStorageSchemaName` changes it):
`wolverine_outgoing_envelopes` (outbox), `wolverine_incoming_envelopes` (durable inbox and local queues),
`wolverine_dead_letters` (messages that ran out of retries), `wolverine_nodes` and friends (node registry and
agent leases). They are created on start; give the service's database user the right to create that schema, or
create it with your migrations.

### When a node dies

Messages a dead node had taken (`owner_id` of that node in `wolverine_incoming_envelopes` /
`wolverine_outgoing_envelopes`) stay in the database. Another node — or the same service after a restart — takes
them over once it has decided the old node is gone: the node's health-check record must be older than
`opts.Durability.StaleNodeTimeout` for `opts.Durability.StaleNodeEjectionThreshold` consecutive checks
(`HealthCheckPollingTime` apart). Nothing is lost, and the receiver's deduplication drops a copy, but it is not instant: in the 2026-12 `kill -9` test the backlog started to move
**about 80 seconds** after the restart (log line `Ejected stale node … after 2 consecutive missed health checks`).
Lower those settings if that is too long for you; a test that waits for delivery after a crash must wait at least
that long. Rows that stay owned by a dead node for minutes, or a growing `wolverine_dead_letters`, are the things to
alert on.

## License

MIT
