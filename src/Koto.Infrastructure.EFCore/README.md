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
| `KotoDbContext` | Abstract DbContext; auto-applies `StronglyTypedIdConvention`; clears domain events after save |
| `Repository<TAgg, TId>` | Generic `IRepository` implementation backed by EF Core |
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

```csharp
public class OrderRepository : Repository<Order, OrderId>
{
    public OrderRepository(AppDbContext ctx) : base(ctx) { }
}
```

Or rely on the registered `IRepository<Order, OrderId>` directly.

## Pagination

```csharp
var page = await context.Orders
    .Where(o => o.CustomerId == customerId)
    .OrderByDescending(o => o.CreatedAt)
    .ToPagedListAsync(page: 1, pageSize: 20, ct);
```

The query must be ordered (`OrderBy`), otherwise page boundaries are undefined.

## Upgrading from 0.4

0.5 makes `EfCoreUnitOfWork.CommitAsync` throw when aggregates raised domain events and no Wolverine outbox is registered (0.4 dropped them silently), and removes `ISpecification<T>` / `Specification<T>` / `SpecificationEvaluator`. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
