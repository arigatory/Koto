# Koto.EventSourcing.Marten

Event Sourcing on PostgreSQL via [Marten](https://martendb.io). Part of the [Koto](https://github.com/arigatory/Koto) suite.

## Install

```bash
dotnet add package Koto.EventSourcing.Marten
```

## What's included

| Type | Purpose |
|---|---|
| `MartenUnitOfWork` | `IUnitOfWork` over a Marten session: several aggregates, documents and integration events commit together |
| `MartenEventSourcedRepository<TAgg, TId>` | Implements `IEventSourcedRepository<TAgg, TId>` — the port itself is in Koto.Application, so the application layer never references this package |
| `InlineProjection<TReadModel, TId>` | Base for inline single-stream projections |
| `AsyncProjection<TReadModel, TId>` | Base for async daemon single-stream projections |
| `AddKotoMarten()` | Registers Marten, the repository, the unit of work and the Wolverine outbox over Marten |
| `AddKotoMartenWithoutOutbox()` | The same for a service that does not run Wolverine |

## Usage

### 1 — Define an event-sourced aggregate

The base class `EventSourcedAggregateRoot<TId>` lives in **Koto.Domain**: the domain project references
`Koto.Domain` only, and this package belongs to infrastructure.

```csharp
using Koto.Domain;

public sealed class Order : EventSourcedAggregateRoot<OrderId>
{
    public decimal Total { get; private set; }
    public bool IsShipped { get; private set; }

    public static Order Place(OrderId id, decimal total, DateTimeOffset now)
    {
        var order = new Order();
        order.RaiseEvent(new OrderPlaced(Guid.NewGuid(), now, id, total));
        return order;
    }

    public Result Ship(DateTimeOffset now)
    {
        if (IsShipped) return new OrderAlreadyShipped(Id);

        RaiseEvent(new OrderShipped(Guid.NewGuid(), now));
        return Result.Ok;
    }

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case OrderPlaced e: Total = e.Total; break;
            case OrderShipped:  IsShipped = true; break;
        }
    }

    private Order() { }
}
```

### 2 — Register

```csharp
builder.Services.AddKotoMarten(
    builder.Configuration.GetConnectionString("Db")!,
    opts =>
    {
        // optional extra Marten config
        opts.Projections.Add<OrderSummaryProjection>(ProjectionLifecycle.Async);
    },
    asyncDaemon: DaemonMode.HotCold);   // async projections, any number of replicas

builder.Host.UseWolverine(opts => opts.UseKotoInProcessMessaging(typeof(PlaceOrderHandler).Assembly));
```

`AddKotoMarten` integrates Marten with Wolverine (`IntegrateWithWolverine`): Wolverine keeps its envelopes in
Marten's database and every sending endpoint is durable. **Do not also call `UseKotoDurableOutbox`** — that is the
EF Core road, and Wolverine refuses two message stores at start. A service without Wolverine registers Marten with
`AddKotoMartenWithoutOutbox`; publishing an integration event there fails at commit instead of being lost.

Defaults worth knowing:

- **Schema, two paths.** In `Development` (and without a host, as in a console) Marten creates and updates the schema
  on first use (`AutoCreate.CreateOrUpdate`). Anywhere else it does not touch it (`AutoCreate.None`) and the host checks
  at start that the database matches (`AssertDatabaseMatchesConfigurationOnStartup`): a service whose migration did not
  run stops at start with the list of differences, not at its first request.
  - The schema is migrated by a deployment step (Marten's `db-apply`, a migration script): nothing to write.
  - The application owns its schema: one line, `builder.Services.AddKotoMarten(connectionString).ApplyAllDatabaseChangesOnStartup();`.

  The event types of the domain's event-sourced aggregates (the aggregates the application's handlers name) are
  registered up front, so both the check and the migration see the event store. **Register every document type** the
  service stores (`opts => opts.Schema.For<Receipt>()`; projections register theirs): the check and the migration see
  only registered types. A commit that writes a type registered nowhere throws in every environment and names the line
  to add — in Development Marten would create its table on the fly, and in production the table would be missing. The library's own tables — Wolverine's
  (envelopes, nodes) and `koto.consumed_messages` — create themselves when the host starts,
  in every environment, so the database user in production needs the right to create tables; migrations
  manage only the schema of the domain. A test host runs in `Development`
  (`WebApplicationFactory` does by default; with `Host.CreateDefaultBuilder()` call `.UseEnvironment(Environments.Development)`).
- **Async daemon:** `DaemonMode.HotCold` with more than one replica (one node runs the projections, another takes
  over when it dies); `DaemonMode.Solo` only with a single replica. `null` — no daemon, no async projections.

### 3 — Use the repository

```csharp
public sealed class PlaceOrderHandler(IEventSourcedRepository<Order, OrderId> orders, TimeProvider clock)
    : ICommandHandler<PlaceOrderCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand cmd, CancellationToken ct = default)
    {
        var order = Order.Place(OrderId.New(), cmd.Total, clock.GetUtcNow());
        orders.Append(order);    // staged: TransactionBehavior commits it
        return order.Id.Value;   // the raw id goes to the wire
    }
}
```

### 4 — Write a projection

```csharp
public sealed class OrderSummaryProjection : AsyncProjection<OrderSummary, Guid>
{
    public OrderSummary Create(OrderPlaced e) => new(e.OrderId, e.Total, false);
    public OrderSummary Apply(OrderShipped _, OrderSummary current) =>
        current with { IsShipped = true };
}
```

## Concurrent commands

Two commands that load the same aggregate and both change it cannot both win. `EventSourcedAggregateRoot.Version`
is the number of stored events; the repository starts a new stream for a new aggregate and appends to a loaded one
with the version it was loaded at. If another command stored events in between (or started a stream with the same
id), the commit throws `System.Data.DBConcurrencyException` and nothing is saved. `TransactionBehavior` rolls the
attempt back and runs the command again in the same scope, and after the last attempt answers
`general.aggregate.conflict` (409).

Marten logs a lost race itself, before Koto repeats the command: `Error` lines in the category `Marten.IDocumentStore`
("Marten encountered an exception executing select …mt_quick_append_events", "Failure trying to rollback after a failed
unit of work"). Do not alert on that category, or silence it (`"Logging": { "LogLevel": { "Marten.IDocumentStore":
"Critical" } }`), which hides its other errors too; a command that fails is still logged by `LoggingBehavior`. With
`AddKotoObservability` the `Logging` settings do not apply (it installs Serilog): filter by the category in the log
backend.

A command over two streams other commands append to at the same time (a payment from one till to another) locks them
first: `await tills.LockAsync([command.From, command.To], ct)` at the start of the handler, before reading them. The
repository makes one round trip in the transaction of the command: `SET LOCAL lock_timeout = '2s'`, then
`SELECT id FROM mt_streams WHERE id = ANY(@ids) ORDER BY id FOR UPDATE` under a `statement_timeout` of two seconds, which
is put back right after it. So the commands wait in turn instead of conflicting, and the lock waits two seconds in all,
however many commands hold the streams in turn (`lock_timeout` alone bounds each wait, not their sum); then the attempt
is a lost race (`55P03`) that `TransactionBehavior` repeats. A `statement_timeout` of your own shorter than two seconds
does not shorten the lock, and a lock cancelled earlier than its two seconds (an administrator's `pg_cancel_backend`) is
not a lost race: it fails with `57014`. See "Locking two aggregates" in Koto.Application.
The two-second `lock_timeout` holds only inside `LockAsync` (to the end of that command's transaction); Koto sets none for
other commands. So a command that writes a locked stream without `LockAsync` waits for it with no limit, holding its
pooled connection. A timeout in the connection string would hold for everything that uses the string, Marten's
schema migrations and Wolverine's tables included, and has not been measured.

The unit of work is a database transaction on the session, held while the handler runs: SQL the handler runs on
`session.Connection` commits and rolls back with the command. A commit that fails — a domain event handler refuses or
throws, a conflict, an integration event without a route — rolls the transaction back and forgets the attempt, as
`RollbackAsync` does, so the next command of the scope (or a later `CommitAsync`) writes nothing of it. Each commit
takes a fresh Wolverine outbox, so the integration events of a failed attempt never leave with a later commit of the
scope.

A session of the store is not saved by a Wolverine handler: `SaveChangesAsync` in the flow of one, outside the
transaction of a command it sent, throws before Marten writes (ADR-042) — the scope's `IDocumentSession` and a session the
handler opened from `IDocumentStore` alike. The handler sends a command through `ICqrsDispatcher`.

Saving the session is committing that transaction, so while a command runs only the unit of work does it:
`session.SaveChangesAsync()` in a handler (or in a domain event handler) throws and the command rolls back. Outside a
command the session saves as usual.

## Integration events

Publish them through `IIntegrationEventPublisher`; `MartenUnitOfWork` writes them in the commit's transaction and
Wolverine sends them after it. A failed command (rollback) sends nothing. An event that nothing receives — no Kafka
topic (`PublishIntegrationEvents`), no consumer of the service — is not dropped: the commit rolls back with an
exception that names the event and the line to add:

```csharp
accounts.Append(account);
await publisher.PublishAsync(new AccountOpenedV1(account.Id.Value), ct); // waits for the commit
return Result.Ok;                                                       // TransactionBehavior commits
```

## Domain events

The commit hands the new events of the staged aggregates to their `IDomainEventHandler<TEvent>`s before it writes the
streams, in the same transaction (ADR-040), as `EfCoreUnitOfWork` does: a handler may load and `Append` another
aggregate (its events are handled in the next round) and publish integration events; a refusal rolls everything back.
Until the commit the repository returns a staged aggregate as it is now, so a handler sees the command's change.

## Read models over several streams

Marten's own projections (`InlineProjection`, `AsyncProjection`) build a document from the events of one stream. A
document that shows several aggregates is a read model of Koto.Application (ADR-045): a handler of the domain event asks
for its refresh, `readModels.Refresh<CrewSheetProjection, CrewId>(crew)`, and the commit runs the projection once,
after the last domain event handler, in the same transaction:

```csharp
public sealed class CrewSheetProjection(
    IEventSourcedRepository<Crew, CrewId> crews, IEventSourcedRepository<Job, JobId> jobs, IDocumentSession session)
    : IReadModelProjection<CrewId>
{
    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<CrewId> keys, CancellationToken ct)
    {
        foreach (var key in keys)
        {
            var crew = (await crews.GetByIdAsync(key, ct))!;      // a staged aggregate as it is now, otherwise its stream
            var done = 0;
            foreach (var id in crew.Jobs)
                if ((await jobs.GetByIdAsync(new JobId(id), ct))!.Done) done++;

            session.Store(new CrewSheet { Id = key.Value, Jobs = crew.Jobs.Count, Done = done });   // written with the streams
        }

        return AppResult.Ok;
    }
}
```

Before the projections run, the unit of work takes an advisory lock per key until the transaction ends, so a second
command that refreshes the same key waits for the first to commit and reads its events (two seconds in all, then the
attempt loses the race and the command repeats). The document type is registered like every other
(`opts.Schema.For<CrewSheet>()`).

## Long streams

`GetByIdAsync` replays the whole stream (about 30 ms for 5 000 events on a laptop). For aggregates with long
histories keep a snapshot that Marten updates in the commit's transaction —
`opts.Projections.Snapshot<Account>(SnapshotLifecycle.Inline)` — and read it for queries, or close the books
periodically (a new stream that starts from the balance). Keep loading the aggregate itself through the repository:
that is what the version check needs.

## Using Marten alongside EF Core

Marten and `Koto.Infrastructure.EFCore` can share the same PostgreSQL instance. Marten manages event streams (`mt_events`, `mt_streams`); EF Core manages read models and other entities.

## Atomic multi-stream commits

```csharp
// a transfer: events in two streams + an idempotency marker — one transaction
accounts.Append(from);
accounts.Append(to);
session.Store(new ProcessedOperation($"transfer:{operationId}"));
await unitOfWork.CommitAsync(ct);   // MartenUnitOfWork, registered by AddKotoMarten (TryAddScoped)
```

`Append` is the only way to save: the unit of work writes the streams at commit. The uncommitted events of the
aggregates are cleared only after the commit succeeds; `RollbackAsync` discards everything that was staged.

## Upgrading from 0.5.0-preview.11

Nothing to change in the code. New: the commit refreshes the read models a command asked for and locks their keys
([Read models over several streams](#read-models-over-several-streams)). Guide:
[From 0.5.0-preview.11 to preview.12](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview11-to-preview12).

## Upgrading from 0.5.0-preview.10

- `LockAsync` waits two seconds in all. Before, a stream that many commands held in turn could be waited for much
  longer (each wait was shorter than two seconds), up to the command timeout of Npgsql, which answered 500. Now such an
  attempt is a lost race: the command is repeated and, after `maxAttempts`, answers 409. Nothing to change in the code.
  Guide: [From 0.5.0-preview.10 to preview.11](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview10-to-preview11).

## Upgrading from 0.5.0-preview.9

- `AddKotoMarten` now integrates with Wolverine; a service without Wolverine calls `AddKotoMartenWithoutOutbox`.
  A Marten service with Wolverine drops `UseKotoDurableOutbox`.
- Appends check the version: concurrent changes of one aggregate now fail with `DBConcurrencyException` instead of
  both being stored.
- Outside `Development` the schema is no longer changed on start: migrate it, or add
  `.ApplyAllDatabaseChangesOnStartup()` to `AddKotoMarten(…)` (it returns Marten's configuration now). In `Development`
  it is `AutoCreate.CreateOrUpdate` (was `All`, which may drop and recreate objects).
- `EventSourcedAggregateRoot` has a `Version`: an aggregate that declared its own renames it.
- `IEventSourcedRepository.LockAsync(ids)` locks streams in the order of their ids.
- `IEventSourcedRepository.SaveAsync` is gone: `Append` and let the unit of work commit. The commit runs the domain
  event handlers of the aggregates' events (ADR-040); a Wolverine handler does not take `IDocumentSession` (ADR-042).
- `session.SaveChangesAsync()` while a command runs throws: it committed the command's transaction halfway. Store the
  documents and return; the unit of work commits them. `IUnitOfWork.CommitAsync` from the handler throws the same way.
- A session saved by a Wolverine handler (or a consumer in `ToCommandAsync`) outside a command throws at the save.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 moves Marten from 8.37 to 9.x (9.64 since 0.5.0-preview.6, together with WolverineFx 6) — a major version of Marten. The package API is unchanged, but re-check your projections against the Marten 9 release notes. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
