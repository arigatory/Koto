# Koto.Infrastructure.EFCore

EF Core 10 integration for the [Koto](https://github.com/arigatory/Koto) DDD suite: generic repository, strongly-typed ID converters, pagination, and Wolverine outbox wiring.

## Install

```bash
dotnet add package Koto.Infrastructure.EFCore
dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL  # or your preferred provider
```

## What's included

| Type | Purpose |
|---|---|
| `KotoDbContext` | Abstract DbContext: strongly typed ids, an optimistic concurrency token on every aggregate, a check that aggregates load whole, and no silent loss of domain events |
| `Repository<TAgg, TId>` | Generic `IRepository` implementation backed by EF Core; takes a `RepositoryContext` |
| `HasNoConcurrencyCheck()` | Opts one aggregate out of the concurrency check (the last writer wins) |
| `StronglyTypedIdValueConverter<TId, TRaw>` | EF Core `ValueConverter` for `StronglyTypedId<T>` properties |
| `StronglyTypedIdConvention` | Auto-applies converters to all strongly-typed ID properties |
| `AddKotoEFCore<TContext>()` | Registers the DbContext via Wolverine's EF Core integration |
| `AddKotoEFCoreWithoutOutbox<TContext>()` | Registers the DbContext, repository and unit of work for a service that does not run Wolverine |

## Usage

### 1 — Define your DbContext

```csharp
public class AppDbContext : KotoDbContext
{
    public AppDbContext(DbContextOptions options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
```

`StronglyTypedIdConvention` is applied automatically — no manual `HasConversion` calls needed.

### Parallel requests cannot break an aggregate's rules

Every aggregate root gets an optimistic concurrency token, with no code in your configuration:

- on PostgreSQL it is the `xmin` system column (no migration: the column already exists);
- on other providers it is a `Version` column (`long`) that Koto increments; add it with a migration.

A change of any part of the aggregate (a new order line, a changed owned value) is checked against the root's token too,
so two requests that both read "9 lines of 10" cannot both add the tenth. The request that loses the race is not an
exception for the caller: `TransactionBehavior` (Koto.Application) rolls the attempt back and runs the command again in the
same scope and, if it keeps losing, answers `general.aggregate.conflict` (409). A unique-key violation is answered with `general.aggregate.already-exists` (409).

```csharp
// The last writer wins, on purpose: an append-only log, a cache entry.
modelBuilder.Entity<AuditEntry>().HasNoConcurrencyCheck();
```

### An aggregate loads whole

`GetByIdAsync` returns the root with all its parts, or the model does not build. Map each part as an owned type
(`OwnsOne` / `OwnsMany`) or load it with the root:

```csharp
modelBuilder.Entity<Order>(b =>
{
    b.HasMany(o => o.Lines).WithOne();
    b.Navigation(o => o.Lines).AutoInclude();    // without it the model refuses to build
});
```

A navigation to another aggregate root is not a part and is not checked: keep that aggregate's id instead.

### 2 — Register

```csharp
// Program.cs
builder.Services.AddKotoEFCore<AppDbContext>(opts =>
    opts.UseNpgsql(builder.Configuration.GetConnectionString("Db")));

// Wolverine setup — durable outbox (required for events to be delivered), Koto.Messaging.Wolverine.Postgres
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(connectionString);                       // envelopes in Postgres + EF Core transactions
    opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly);      // handlers: discovery, durable queues, retries
});
```

### Domain events: one road

`AddKotoEFCore` registers `EfCoreUnitOfWork<TContext>` as the default `IUnitOfWork` (`TryAddScoped` — your own
registration wins). On `CommitAsync` it collects the uncommitted domain events of tracked aggregates and writes them
into Wolverine's EF Core outbox in the same transaction as your entity changes; Wolverine delivers them after the
commit. This is the only road, whether the commit runs in `TransactionBehavior` (HTTP endpoints) or in a Wolverine
handler: every event is delivered once. Do not add Wolverine's `PublishDomainEventsFromEntityFrameworkCore` — on
top of the unit of work it delivers every event twice, and `UseKotoDurableOutbox` refuses to start with it.

```csharp
public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand command, CancellationToken ct = default)
{
    var placed = Order.Place(...);         // AddDomainEvent(...) inside
    if (placed.IsFailure) return placed.Errors;

    _orders.Add(placed.Value);
    await _publisher.PublishAsync(new OrderPlacedV1(placed.Value.Id.Value), ct); // integration event: waits for the commit
    return placed.Value.Id.Value;          // TransactionBehavior commits: entities + both events, one transaction
}
```

Integration events published through `IIntegrationEventPublisher` ride the same commit and are dropped by a
rollback. A domain event nobody reacts to is marked `[NotPublished]`; any other domain event without a handler stops
the start (see Koto.Messaging.Wolverine.Postgres).

If there are events and no Wolverine outbox (`IDbContextOutbox`) is registered, `CommitAsync` **throws** instead of
saving and dropping them silently — configure Wolverine or register your own `IUnitOfWork` that dispatches them.

A direct `dbContext.SaveChangesAsync()` with pending domain events throws for the same reason: commit through
`IUnitOfWork`. A Wolverine handler under `AutoApplyTransactions()` / `[Transactional]` needs nothing extra: before
Wolverine saves, Koto puts the aggregates' events into the handler's outbox (`AddKotoEFCore` registers its own
scraper). Events already committed through `IUnitOfWork` are gone from the aggregates, so each is delivered once
(ADR-030 §6). Wolverine's `PublishDomainEventsFromEntityFrameworkCore` stays refused. Such a handler returns an
integration event as a cascading message (it rides the same outbox): `IIntegrationEventPublisher` hands the event to
`IUnitOfWork`, and nobody commits that one here.

The unit of work is a database transaction held while the handler runs: raw SQL a handler runs itself
(`ExecuteUpdateAsync`, `ExecuteSqlAsync`) commits with the command, rolls back with it and is not repeated by a lost race.
A rollback also forgets the tracked changes, the queued integration events and the outbox envelopes, and every commit
takes a fresh outbox, so a failed attempt never sends anything with a later commit of the scope.

`SaveChangesAsync` inside a transaction you opened yourself (`Database.BeginTransactionAsync`) keeps the events on the
aggregates, and committing that transaction **throws** while they are unpublished: only a Wolverine handler's commit
takes them there. A command dispatched inside a Wolverine handler under `AutoApplyTransactions()` joins Wolverine's
transaction (`HasActiveTransaction` is `true`), and Wolverine commits it.

### Without Wolverine

A service whose aggregates raise no domain events does not need Wolverine. One call replaces the
hand-written `AddDbContext` + repository + `IUnitOfWork` registrations:

```csharp
builder.Services.AddKotoEFCoreWithoutOutbox<AppDbContext>(opts =>
    opts.UseNpgsql(builder.Configuration.GetConnectionString("Db")));
```

It registers `EfCoreUnitOfWork<TContext>` as the default `IUnitOfWork` (TryAdd — your own wins). There is
no outbox, so the first domain event an aggregate raises makes `CommitAsync` throw rather than be lost:
that is the signal to move to `AddKotoEFCore` with Wolverine.

### 3 — Use a repository

Rely on the registered `IRepository<Order, OrderId>`, or derive a repository for extra queries:

```csharp
public class OrderRepository(RepositoryContext context) : Repository<Order, OrderId>(context);
```

`AddKotoEFCore` registers `RepositoryContext` for the scope's context (and no second `DbContext` service, so Wolverine's
`AutoApplyTransactions()` works). In a test without a container: `new Repository<Order, OrderId>(new RepositoryContext<AppDbContext>(db))`.

## Pagination

```csharp
var page = await context.Orders
    .Where(o => o.CustomerId == customerId)
    .OrderByDescending(o => o.CreatedAt)
    .ToPagedListAsync(page: 1, pageSize: 20, ct);
```

The query must be ordered (`OrderBy`), otherwise page boundaries are undefined.

## Upgrading from 0.5.0-preview.9

- Every aggregate gets a concurrency token: `xmin` on PostgreSQL, a `Version` column (migration) elsewhere;
  `HasNoConcurrencyCheck()` to opt out.
- A part of an aggregate must be owned or `AutoInclude`d, or the model throws.
- `Repository<TAgg, TId>` takes a `RepositoryContext`; `KotoDbContext` is not registered as a service.
- A direct `SaveChangesAsync` with pending domain events throws; a hand-written unit of work calls
  `ClearDomainEvents()` before it saves. Delete `PublishDomainEventsFromEntityFrameworkCore`.
- The unit of work holds a database transaction while the handler runs; the repeat of a command after a lost race
  runs in the same scope after a full rollback (ADR-035). Raw SQL in a handler is part of the command.
- `SaveChanges` inside an explicit `BeginTransaction` with pending domain events throws at commit: commit through the
  unit of work.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 makes `EfCoreUnitOfWork.CommitAsync` throw when aggregates raised domain events and no Wolverine outbox is registered (0.4 dropped them silently), and removes `ISpecification<T>` / `Specification<T>` / `SpecificationEvaluator`. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
