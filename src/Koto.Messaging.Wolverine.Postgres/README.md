# Koto.Messaging.Wolverine.Postgres

Durable PostgreSQL-backed `IProcessedMessageStore` for [Koto.Messaging.Wolverine](https://www.nuget.org/packages/Koto.Messaging.Wolverine): consumer idempotency that survives service restarts.

## Why

`IntegrationEventConsumerBase<TEvent>` deduplicates events via `IProcessedMessageStore`. The default in-memory store loses its state on restart — with Kafka's at-least-once delivery that means real duplicate processing in production. This package stores processed message ids in PostgreSQL instead.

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

- The deduplication window comes from `KotoWolverineOptions.IdempotencyWindow` (default 24 h) — the same option the in-memory store uses.
- Schema/table/index are created on first use (`CREATE ... IF NOT EXISTS`); set `AutoCreateSchema = false` to manage them with your migrations:

```sql
CREATE SCHEMA IF NOT EXISTS koto;
CREATE TABLE IF NOT EXISTS koto.processed_messages (
    message_id   uuid PRIMARY KEY,
    processed_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_processed_messages_processed_at
    ON koto.processed_messages (processed_at);
```

- A background service deletes entries older than the idempotency window every `CleanupInterval`.
- Call order relative to `AddKotoWolverine` does not matter.

## Semantics

Delivery stays **at-least-once**: the store marks an event as processed *after* your `ConsumeAsync` completes, outside a shared transaction. A crash in between redelivers the event. For strict business-level deduplication use a deterministic operation id with a unique constraint in the consumer's own storage (see the Koto ledger patterns).

## Durable outbox (EF Core services)

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(connectionString);            // envelopes in Postgres + EF Core transactions
    opts.UseKotoKafka(kafka, "my-service", typeof(SomeHandler).Assembly)   // the consumer group is required
        .PublishIntegrationEvents(typeof(OrderPlacedV1).Assembly);
    // a worker without Kafka: opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly);
});
builder.Services.AddKotoEFCore<ShopDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddKotoWolverine();
```

(A Marten service does not call `UseKotoDurableOutbox`: `AddKotoMarten` keeps Wolverine's envelopes in Marten.)

What it guarantees:

- **Domain events** reach in-process handlers exactly once, with the commit. They take one road:
  `IUnitOfWork.CommitAsync` (`EfCoreUnitOfWork`) writes them into the outbox in the commit's transaction, whether the
  commit runs in `TransactionBehavior` or in a Wolverine handler. Do not switch on Wolverine's
  `PublishDomainEventsFromEntityFrameworkCore`: on top of the unit of work it delivers every event twice, and the
  startup check refuses it.
- **Integration events** published through `IIntegrationEventPublisher` travel with the same commit and are dropped by
  a rollback: other services never hear about a command that failed.
- **Every domain event has somewhere to go.** Once the host has started, a check goes through the domain events in the
  assemblies of the service's aggregates. An event without a handler (or a `DomainEventTranslator`) stops the start
  with its name: Wolverine would otherwise drop it with an informational "No routes" line. Mark an event nobody reacts
  to with `[NotPublished]` (Koto.Domain); the unit of work does not publish it, and a marked event that gains a
  handler stops the start too.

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
(`HealthCheckPollingTime` apart). Nothing is lost and, with translators that derive the event id, nothing is
duplicated at the receiver, but it is not instant: in the 2026-12 `kill -9` test the backlog started to move
**about 80 seconds** after the restart (log line `Ejected stale node … after 2 consecutive missed health checks`).
Lower those settings if that is too long for you; a test that waits for delivery after a crash must wait at least
that long. Rows that stay owned by a dead node for minutes, or a growing `wolverine_dead_letters`, are the things to
alert on.

## License

MIT
