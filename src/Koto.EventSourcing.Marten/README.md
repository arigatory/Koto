# Koto.EventSourcing.Marten

Event Sourcing on PostgreSQL via [Marten](https://martendb.io). Part of the [Koto](https://github.com/arigatory/Koto) suite.

## Install

```bash
dotnet add package Koto.EventSourcing.Marten
```

## What's included

| Type | Purpose |
|---|---|
| `MartenUnitOfWork` | `IUnitOfWork` over a Marten session: several aggregates and documents commit together |
| `MartenEventSourcedRepository<TAgg, TId>` | Implements `IEventSourcedRepository<TAgg, TId>` — the port itself is in Koto.Application, so the application layer never references this package |
| `MartenEventSourcedRepository<TAgg, TId>` | Marten-backed implementation |
| `InlineProjection<TReadModel, TId>` | Base for inline single-stream projections |
| `AsyncProjection<TReadModel, TId>` | Base for async daemon single-stream projections |
| `AddKotoMarten()` | Registers Marten and the generic repository |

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
    });
```

### 3 — Use the repository

```csharp
public sealed class PlaceOrderHandler(IEventSourcedRepository<Order, OrderId> orders, TimeProvider clock)
    : ICommandHandler<PlaceOrderCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand cmd, CancellationToken ct = default)
    {
        var order = Order.Place(OrderId.New(), cmd.Total, clock.GetUtcNow());
        await orders.SaveAsync(order, ct);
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

`SaveAsync` stays as the shortcut for one aggregate (`Append` + commit). The uncommitted events of the
aggregates are cleared only after the commit succeeds; `RollbackAsync` discards everything that was staged.

## Upgrading from 0.4

0.5 moves Marten from 8.37 to 9.x (9.64 since 0.5.0-preview.6, together with WolverineFx 6) — a major version of Marten. The package API is unchanged, but re-check your projections against the Marten 9 release notes. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
