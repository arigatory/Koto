# Koto.Messaging.Wolverine.Postgres

Durable PostgreSQL-backed `IProcessedMessageStore` for [Koto.Messaging.Wolverine](https://www.nuget.org/packages/Koto.Messaging.Wolverine): consumer idempotency that survives service restarts.

## Why

`IntegrationEventConsumerBase<TEvent>` deduplicates events via `IProcessedMessageStore`. The default in-memory store loses its state on restart — with Kafka's at-least-once delivery that means real duplicate processing in production. This package stores the claims of `(consumer, message id)` in PostgreSQL instead, and joins the consumer's own transaction when Wolverine holds one; outside the `Development` environment a service with consumers does not start without a durable store.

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
- Schema/table/index are created on first use (`CREATE ... IF NOT EXISTS`); set `AutoCreateSchema = false` to manage them with your migrations:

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
`INSERT … ON CONFLICT … RETURNING`: of parallel copies on any number of replicas exactly one runs `ConsumeAsync`, the
others wait for it and are skipped. A failed `ConsumeAsync` releases the claim, so the retry runs again.

**Exactly once with the work** when Wolverine holds an EF Core transaction around the consumer
(`opts.Policies.AutoApplyTransactions()` or `[Transactional]`) on the database of this store: the mark "processed" is an
`UPDATE` in that transaction. The work and the mark commit together; if the commit fails, both roll back and Wolverine's
retry processes the event again.

**At least once** otherwise (the consumer commits through `ICqrsDispatcher`, works with Marten, calls another service,
or its database is another one): the mark is written after `ConsumeAsync`. A crash in between leaves a claim that
expires after `IdempotencyClaimTimeout`, and the event is processed again. For strict business-level deduplication use
a deterministic operation id with a unique constraint in the consumer's own storage (see the Koto ledger patterns).

## Upgrading from 0.5.0-preview.9

The store now uses the table `koto.consumed_messages`. The table of 0.5.0-preview.9 (`koto.processed_messages`,
`message_id` as the key, `processed_at`) is **left as it is**: replicas of the old version keep using it during a
rolling deploy and do not fail. The two tables do not share state, so a copy processed by an old replica and
redelivered to a new one within the `IdempotencyWindow` is processed once more; deploy when the consumers have caught up.
Drop `koto.processed_messages` once no old replica runs. A table with the old shape under the configured name stops the
store with an explanation; it is never dropped. With `AutoCreateSchema = false` create the table above in your migration.

`UseKotoDurableOutbox` no longer switches on Wolverine's domain event scraping and refuses it; every domain event of an
EF Core aggregate needs a handler or `[NotPublished]`. Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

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

- **Domain events** reach in-process handlers exactly once, with the commit. They take one road:
  `IUnitOfWork.CommitAsync` (`EfCoreUnitOfWork`) writes them into the outbox in the commit's transaction, whether the
  commit runs in `TransactionBehavior` or in a Wolverine handler. When Wolverine commits instead
  (`AutoApplyTransactions()`, `[Transactional]`), Koto's own scraper (registered by `AddKotoEFCore`) puts them into
  the same outbox, and does nothing for events the unit of work already took. Do not switch on Wolverine's
  `PublishDomainEventsFromEntityFrameworkCore`: on top of the unit of work it delivers every event twice, and the
  startup check refuses it.
- **Integration events** published through `IIntegrationEventPublisher` travel with the same commit and are dropped by
  a rollback: other services never hear about a command that failed.
- **Every domain event has somewhere to go.** Once the host has started, a check goes through the domain events in the
  assemblies of the service's aggregates. An event without a handler (or a `DomainEventTranslator`) stops the start
  with its name: Wolverine would otherwise drop it with an informational "No routes" line. Mark an event nobody reacts
  to with `[NotPublished]` (Koto.Domain); the unit of work does not publish it, and a marked event that gains a
  handler stops the start too. Events that only event-sourced aggregates (Marten) create stay in their stream and are
  not checked.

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
