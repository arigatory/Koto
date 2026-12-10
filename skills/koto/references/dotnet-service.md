# Building a .NET service with Koto

Exact signatures can shift between minor releases (Koto is pre-1.0; the current line is **0.5.0-preview.10**) — before writing code against a package, skim its README (`src/<Package>/README.md` in the Koto repo, or the nuget.org package page). How to write the domain itself — rules, errors, value objects, tests — is in [domain-as-spec.md](domain-as-spec.md); the error model and the migration checklists are in [error-model.md](error-model.md). The whole recipe below exists as a compiled service: `samples/Shop` in the Koto repo.

## Package selection

| Layer / need | Package |
|---|---|
| Domain model (always) | `Koto.Domain` — zero deps: `AggregateRoot<TId>`, `EventSourcedAggregateRoot<TId>`, `Entity<TId>`, `ValueObject`, `StronglyTypedId<T>`, `Result` / `Result<T>`, abstract `Error` (catalog of records), `Errors.General`, `DomainEvent`, `[NotPublished]`; carries the analyzers KOTO001–005 |
| Application layer (always) | `Koto.Application` — `ICommand`/`IQuery` + handlers, `ICqrsDispatcher`, behaviors, `AppResult` / `AppResult<T>`, `EnrichedError`, `Envelope<T>`, `IRepository`, `IUnitOfWork`, `PagedList<T>`, integration contracts (`IntegrationEvent`, `IIntegrationEventPublisher`), `CorrelationContext`, start-up checks (`ValidateKoto`) |
| Request validation | `Koto.Validation` — FluentValidation v12 extensions (`MustBeValueObject`, `MustBeValueObjectOrNull`, `MustBePresent`, `ListMustContainNumberOfItems`), `AddValidationBehavior()`, `AddKotoValidation(asm)` |
| State-based persistence | `Koto.Infrastructure.EFCore` — `KotoDbContext` (concurrency token, aggregate loading check), `Repository<TAgg,TId>`, `EfCoreUnitOfWork<TContext>`, strongly-typed-id conventions, `ToPagedListAsync`, `AddKotoEFCore<TContext>` (with the Wolverine outbox) / `AddKotoEFCoreWithoutOutbox<TContext>` |
| Event sourcing (storage) | `Koto.EventSourcing.Marten` — implements `IEventSourcedRepository<,>` (the port is in `Koto.Application`), `MartenUnitOfWork`, projections; `AddKotoMarten` (with Wolverine) / `AddKotoMartenWithoutOutbox` |
| HTTP API (FastEndpoints) | `Koto.Api.FastEndpoints` — `CommandEndpoint`/`QueryEndpoint`/`Mapped*`, `AddKotoApi`/`UseKotoApi`/`UseKotoFastEndpoints`; pulls in `Koto.Api.AspNetCore` and `Koto.Validation` |
| HTTP API (Minimal API / MVC) | `Koto.Api.AspNetCore` — `AddKotoAspNetCore`, `UseKotoExceptionHandler`, `ToHttpResult()` / `ToActionResult()`, `KotoApiOptions` (status classes, `Map<TException>`), `EnrichmentGuard` |
| Messaging (Wolverine) | `Koto.Messaging.Wolverine` — `AddKotoWolverine`, publisher (through the outbox), `DomainEventTranslator<,>`, `UseKotoInProcessMessaging`, `UseKotoKafka`, consumer bases with idempotency |
| Outbox and durable idempotency (PostgreSQL) | `Koto.Messaging.Wolverine.Postgres` — `UseKotoDurableOutbox(cs)`, `AddPostgresProcessedMessageStore(cs)` |
| Calling other services | `Koto.Infrastructure.Http` — `ServiceHttpClient` (envelope and transport failures → `Result<T>`), `RemoteError`, `HttpErrors`, retries of safe methods, `WithIdempotencyKey`, `X-Service-Key` auth |
| Logs/traces/metrics | `Koto.Observability` — `AddKotoObservability()` (Serilog + OpenTelemetry, Koto spans and metrics) |
| Cron/batch jobs | `Koto.Scheduling` — Quartz: `ScheduledJobBase`, `BatchJobBase<TItem>` (keyset), `UseJobStore` for several replicas |
| Tests (domain/unit) | `Koto.Testing` — `Should()` for results and aggregates (AwesomeAssertions), `Given.History`, `Layers`, `ErrorCatalog`, `DomainMap`, `Scenario`, `FakeRepository`, in-memory persistence |
| Tests (integration) | `Koto.Testing.Integration` — `Concurrently.SendAsync`, `HeaderTestAuthHandler` (+`AddHeaderTestAuthentication`/`WithTestUser`), `Eventually.AssertAsync`, `RawJsonKafkaProducer` |

## Namespaces (`using` lines agents guess wrong)

Most packages put everything in the namespace equal to the package id; the exceptions are listed in full.

| `using` | Brings |
|---|---|
| `Koto.Domain` | all of Koto.Domain: aggregates, `ValueObject`, `StronglyTypedId<T>`, `Result<T>`, `Result`, `Error`, `Errors`, `ErrorList<T>`, `DomainEvent`, `IDomainEvent`, `IHasDomainEvents`, `NotPublishedAttribute` |
| `Koto.Application` | all of Koto.Application: `ICommand`/`IQuery` + handlers, `ICqrsDispatcher`, `AppResult<T>`, `AppResult`, `EnrichedError`, `ForField`/`Enrich`/`WithDetails`, `Envelope<T>`, `IRepository<,>`, `IEventSourcedRepository<,>`, `IUnitOfWork`, `PagedList<T>`, `AddKotoApplication`, `ValidateKoto`, `AggregateConflict`, `CorrelationContext`, `ICorrelationIdAccessor`, integration contracts |
| `Koto.Validation` | `MustBeValueObject`, `MustBeValueObjectOrNull`, `MustBePresent`, `ListMustContainNumberOfItems`, `AddValidationBehavior`, `AddKotoValidation` |
| `Koto.Infrastructure.EFCore` | `KotoDbContext`, `Repository<TAgg,TId>`, `RepositoryContext`, `EfCoreUnitOfWork<TContext>`, `AddKotoEFCore`, `AddKotoEFCoreWithoutOutbox`, `ToPagedListAsync` |
| `Koto.Api.FastEndpoints` | `AddKotoApi`, `UseKotoApi`, `UseKotoFastEndpoints`, `MapKotoFastEndpoints`, `KotoFastEndpointsConfig` |
| `Koto.Api.FastEndpoints.Endpoints` | **`CommandEndpoint<…>`, `QueryEndpoint<…>`, `MappedCommandEndpoint<…>`, `MappedQueryEndpoint<…>`** — every endpoint file needs this one |
| `Koto.Api.FastEndpoints.Extensions` | `User.GetUserId()` and the other `ClaimsPrincipal` helpers |
| `Koto.Api.AspNetCore` | `AddKotoAspNetCore`, `UseKotoExceptionHandler`, `ToHttpResult`/`ToActionResult`, `KotoApiOptions`, `EnrichmentGuardMode` |
| `Koto.Infrastructure.Http` | `ServiceHttpClient`, `RemoteError`, `HttpErrors`, `AddServiceHttpClient`, `AddServiceKey`, `WithIdempotencyKey` |
| `Koto.Messaging.Wolverine` · `.Consuming` · `.Publishing` | `AddKotoWolverine`, `UseKotoKafka`, `UseKotoInProcessMessaging`, `DomainEventTranslator<,>`, `KotoWolverineOptions` · `IntegrationEventConsumerBase<T>`, `IntegrationCommandConsumerBase<T>`, `IProcessedMessageStore` · the Wolverine publisher/dispatcher |
| `Koto.Messaging.Wolverine.Postgres` | `UseKotoDurableOutbox`, `AddPostgresProcessedMessageStore` |
| `Koto.EventSourcing.Marten` · `.Projections` | `MartenEventSourcedRepository<,>`, `MartenUnitOfWork`, `AddKotoMarten`, `AddKotoMartenWithoutOutbox` · `InlineProjection<,>`, `AsyncProjection<,>` |
| `Koto.Observability` | `AddKotoObservability` |
| `Koto.Scheduling` | `ScheduledJobBase`, `BatchJobBase<TItem>`, `AddKotoScheduling` |
| `Koto.Testing.Assertions` · `.Aggregates` · `.Architecture` · `.Catalog` · `.Scenarios` · `.Fakes` | `Should()` · `Given.History<T>` · `Layers` · `ErrorCatalog`, `DomainMap` · `Scenario` · `FakeRepository<,>`, `FakeIntegrationEventPublisher`, `InMemoryRepository<,>`, `InMemoryUnitOfWork`, `AddKotoInMemoryPersistence` |
| `Koto.Testing.Integration` | `Concurrently`, `HeaderTestAuthHandler`, `AddHeaderTestAuthentication`, `WithTestUser`, `Eventually`, `RawJsonKafkaProducer` |

`Envelope` exists twice: `Koto.Application.Envelope` (the API response) and `Wolverine.Envelope` (a message). In a file with both `using`s write `using Envelope = Wolverine.Envelope;`.

## Scaffold recipe (clean architecture, 4 projects)

There is no `dotnet new` template — scaffold by hand.

```
MyService.Domain          → Koto.Domain
MyService.Application     → Koto.Application, Koto.Validation   (+ ProjectRef: Domain)
MyService.Infrastructure  → Koto.Infrastructure.EFCore, Koto.Messaging.Wolverine.Postgres, Npgsql.EntityFrameworkCore.PostgreSQL   (+ ProjectRef: Application)
MyService.Api             → Koto.Api.FastEndpoints, FastEndpoints, Koto.Observability   (+ ProjectRef: Infrastructure)
MyService.Tests           → Koto.Testing, xunit, AwesomeAssertions   (+ ProjectRef: Application)
```

All Koto packages: `dotnet add package <Name> --prerelease` (keep one version across projects, e.g. `<PackageReference Include="Koto.Domain" Version="0.5.0-preview.10" />`). `net10.0`, nullable and implicit usings on.

### Domain

Folder per aggregate (`Orders/Order.cs`, `Orders/OrderErrors.cs`, `Orders/OrderEvents.cs`). The full recipe is in [domain-as-spec.md](domain-as-spec.md); the short form:

```csharp
public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static OrderId New() => new(Guid.NewGuid());
}

public sealed record OrderHasNoLines() : Error("shop.order.no-lines", "An order needs at least one line.");

public sealed record OrderAlreadyCancelled(OrderId OrderId) : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record OrderPlacedDomainEvent(OrderId OrderId, CustomerId CustomerId) : DomainEvent;   // the base adds EventId only — no clock

public sealed record OrderCancelledDomainEvent(OrderId OrderId, string Reason) : DomainEvent;

public sealed class Order : AggregateRoot<OrderId>
{
    private Order(OrderId id, CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset placedAt) : base(id)
    {
        CustomerId = customerId;
        Lines = lines;
        PlacedAt = placedAt;
    }

    public CustomerId CustomerId { get; }
    public IReadOnlyList<OrderLine> Lines { get; }
    public DateTimeOffset PlacedAt { get; }
    public bool IsCancelled { get; private set; }

    public static Result<Order> Place(CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)
    {
        if (lines.Count == 0) return new OrderHasNoLines();

        var order = new Order(OrderId.New(), customerId, lines, placedAt: now);
        order.AddDomainEvent(new OrderPlacedDomainEvent(order.Id, customerId));
        return order;
    }

    public Result Cancel(string reason, DateTimeOffset now)     // no value to return: Result, ends with Result.Ok
    {
        if (IsCancelled) return new OrderAlreadyCancelled(Id);

        IsCancelled = true;
        AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
        return Result.Ok;
    }
}
```

With EF Core add `private Order() { }` for materialization and give the properties `private set`.

### Application

One file per use case: the command, its validator, its handler.

```csharp
public sealed record PlaceOrderCommand(Guid CustomerId, IReadOnlyList<PlaceOrderLine> Lines) : ICommand<Guid>;

public sealed record PlaceOrderLine(string Product, int Quantity);

public sealed record CustomerNotFound(Guid CustomerId) : Error("shop.customer.not-found", "This customer is not registered.");

public sealed class PlaceOrderHandler(ICustomerRepository customers, IOrderRepository orders, TimeProvider clock)
    : ICommandHandler<PlaceOrderCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand command, CancellationToken ct = default)
    {
        var customer = await customers.GetByIdAsync(new CustomerId(command.CustomerId), ct);
        if (customer is null) return new CustomerNotFound(command.CustomerId);

        var lines = Result.Traverse(command.Lines, line => OrderLine.Create(line.Product, line.Quantity));
        if (lines.IsFailure) return lines.Errors.ForField(nameof(command.Lines));   // every bad line, bound to the field

        var placed = Order.Place(customer.Id, lines.Value, clock.GetUtcNow());
        if (placed.IsFailure) return placed.Errors;                                 // all errors, nothing to add

        var order = placed.Value;
        orders.Add(order);                                 // sync — the write happens when the unit of work commits
        return order.Id.Value;                             // the raw id goes to the wire
    }
}

public sealed record CancelOrderCommand(Guid OrderId, string Reason) : ICommand;      // no result; Reason is required by its type

public sealed class CancelOrderHandler(IOrderRepository orders, TimeProvider clock) : ICommandHandler<CancelOrderCommand>
{
    public async Task<AppResult> HandleAsync(CancelOrderCommand command, CancellationToken ct = default)
    {
        var order = await orders.GetByIdAsync(new OrderId(command.OrderId), ct);
        if (order is null) return new OrderNotFound(command.OrderId);

        return order.Cancel(command.Reason, clock.GetUtcNow());                     // the domain's answer is the handler's answer
    }
}
```

Queries: `record GetOrderQuery(Guid OrderId) : IQuery<OrderDto>` + `IQueryHandler<GetOrderQuery, OrderDto>` with `Task<AppResult<OrderDto>> HandleAsync(...)`; a missing order is `return new OrderNotFound(id);`, never `IQuery<OrderDto?>` (refused at registration). `TimeProvider.System` is registered by `AddKotoApplication` (a registration of yours wins).

Repository interfaces (`IOrderRepository : IRepository<Order, OrderId>`) belong to the **Application** project. The exact contract (do not wrap in `Result<>`):

```csharp
public interface IRepository<TAgg, TId> where TAgg : AggregateRoot<TId> where TId : notnull
{
    Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default);  // null when not found; the whole aggregate
    void Add(TAgg aggregate);      // sync — actual write happens at UoW commit
    void Delete(TAgg aggregate);
}
```

A validator is keyed by the **command** type and calls the domain (a validator of another type stops the start):

```csharp
public sealed class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerValidator() =>
        RuleFor(command => command.Email).MustBeValueObject(Email.Create);   // the error is bound to `email` by the library
}
```

A validator without constructor parameters is a singleton: no state in fields.

### Infrastructure (EF Core)

```csharp
public class OrderDbContext(DbContextOptions<OrderDbContext> options) : KotoDbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<Order>().OwnsMany(o => o.Lines);   // a part of the aggregate: owned, or HasMany + Navigation(...).AutoInclude()
    }
}

public sealed class OrderRepository(RepositoryContext context) : Repository<Order, OrderId>(context), IOrderRepository;
```

`KotoDbContext` applies strongly-typed-id converters, gives every aggregate a concurrency token (`xmin` on PostgreSQL; a `Version` column elsewhere — add a migration), and refuses a model where a part of an aggregate would not load with its root. Another aggregate is referenced by its id, without a navigation. `modelBuilder.Entity<AuditEntry>().HasNoConcurrencyCheck()` only where the last writer should win on purpose.

Registration:

- **With Wolverine** (domain or integration events): `AddKotoEFCore<OrderDbContext>(o => o.UseNpgsql(conn))` — context, `RepositoryContext`, `IRepository<,>`, `IUnitOfWork` (`EfCoreUnitOfWork<TContext>`, TryAdd) and the outbox; plus `UseKotoDurableOutbox(conn)` in `UseWolverine` (Program.cs below).
- **Without Wolverine, no domain events:** `AddKotoEFCoreWithoutOutbox<OrderDbContext>(o => o.UseNpgsql(conn))`. Its `CommitAsync` throws on the first raised domain event — the cue to add Wolverine.
- **Without Wolverine, events dispatched by you:** `AddDbContext<OrderDbContext>(...)`, repositories, and an `IUnitOfWork` of your own that takes the events before it saves (`KotoDbContext` refuses to save events nobody took):

  ```csharp
  public sealed class OrderUnitOfWork(OrderDbContext db) : IUnitOfWork
  {
      public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

      public async Task CommitAsync(CancellationToken ct = default)
      {
          var holders = db.ChangeTracker.Entries<IHasDomainEvents>().Select(e => e.Entity)
              .Where(h => h.DomainEvents.Count > 0).ToList();
          var events = holders.SelectMany(h => h.DomainEvents).ToList();
          foreach (var holder in holders) holder.ClearDomainEvents();
          await db.SaveChangesAsync(ct);
          // dispatch `events` here (after the save; without an outbox a crash in between loses them)
      }

      public Task RollbackAsync(CancellationToken ct = default) { db.ChangeTracker.Clear(); return Task.CompletedTask; }
  }
  ```

Never call `db.SaveChangesAsync()` in a handler (with pending events it throws) and never write with raw SQL there (`ExecuteUpdateAsync` is outside the command's commit): change aggregates, `TransactionBehavior` commits.

### Api

```csharp
public sealed record PlaceOrderRequest(IReadOnlyList<PlaceOrderLine> Lines);

public sealed class PlaceOrderEndpoint : MappedCommandEndpoint<PlaceOrderRequest, PlaceOrderCommand, Guid>
{
    public override void Configure() => Post("/api/orders");
    protected override PlaceOrderCommand ToCommand(PlaceOrderRequest request) =>
        new(User.GetUserId(), request.Lines);   // the customer comes from the claims, not from the body
}
```

Plain `CommandEndpoint<TCommand[, TResult]>` / `QueryEndpoint<TQuery, TResult>` when the request *is* the command; route values bind by name (`Post("/api/meetups/{meetupId}/join")` fills `MeetupId`), and a command bound entirely from the route needs no body. A command without properties is a valid request model — no dummy property. Binding is strict: a non-nullable property missing from the body or `null` is a 400 `general.value.is-required` with `field`; make what may be absent nullable. Query-string parameters (GET) are not checked that way yet — validate them in a validator. Every response is the envelope `{ success, result, errors[], correlationId, timestamp }`. A host that assigns `Config.Endpoints.Configurator` calls `KotoFastEndpointsConfig.ApplyKotoDefaults(ep)` in it. In a Vertical Slice file import only Koto namespaces; reach FastEndpoints types through `using FE = FastEndpoints;` (both have an `ICommand`).

### Program.cs

```csharp
builder.Services.AddKotoApi();                       // envelope, status classes, correlation, exception response
builder.Services.AddFastEndpoints();
builder.Services.AddKotoApplication(
    o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),   // order = execution order
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);             // registers validators only
builder.Services.AddKotoEFCore<OrderDbContext>(o => o.UseNpgsql(conn));
builder.Services.AddScoped<IOrderRepository, OrderRepository>();
builder.Services.AddKotoWolverine();                                               // publisher, idempotency store
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(conn);                                                // outbox in Postgres
    opts.UseKotoInProcessMessaging(typeof(PlaceOrderHandler).Assembly);             // event handlers and translators
});

var app = builder.Build();
app.UseKotoApi();                                    // correlation middleware + exception response
app.UseKotoFastEndpoints();                          // instead of UseFastEndpoints()
```

The host does not start while the wiring is wrong, and the message says what to write (see the table in SKILL.md). `samples/Shop` runs the same wiring on `AddKotoInMemoryPersistence()` instead of a database.

## A worker or console without ASP.NET

The same use cases, the same pipeline, the same checks. With the generic host:

```csharp
var builder = Host.CreateApplicationBuilder(args);
var useCases = typeof(ScanParcelHandler).Assembly;

builder.Services.AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), useCases);
builder.Services.AddKotoValidation(useCases);
builder.Services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(conn));
builder.Services.AddScoped<IParcelRepository, ParcelRepository>();
builder.Services.AddKotoWolverine();
builder.Services.AddPostgresProcessedMessageStore(conn);
builder.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(conn);
    opts.UseKotoInProcessMessaging(useCases);        // or UseKotoKafka(kafka, "parcels", partitions: 12, useCases)
});
builder.Services.AddHostedService<ScannerPoller>();

await builder.Build().RunAsync();                    // start-up checks run before the first command

sealed class ScannerPoller(IServiceScopeFactory scopes, IScanner scanner) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var scan in scanner.ReadAsync(stop))
        {
            await using var scope = scopes.CreateAsyncScope();          // one scope per command: its own unit of work
            var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
            var result = await dispatcher.SendAsync(new ScanParcelCommand(scan.ParcelId, scan.At), stop);
            if (result.IsFailure) { /* log result.FirstError.Code; the command was refused, not crashed */ }
        }
    }
}
```

Without the generic host (a CLI tool, a test with a bare `ServiceCollection`): add `services.AddLogging()` when `AddLoggingBehavior()` is on, build the provider, call `provider.ValidateKoto()` (otherwise the first dispatch runs the checks), and create a scope per command as above. A prototype without a database: `services.AddKotoInMemoryPersistence()` + repositories deriving from `InMemoryRepository<TAgg, TId>` (scoped) + `AddTransactionBehavior()` — writes land on commit, like a database.

## Concurrency and repeated commands

- Every aggregate has a concurrency token; two requests that change one aggregate cannot both win. `TransactionBehavior` repeats the losing command in a new scope (`AddTransactionBehavior(maxAttempts: 3)` by default), then answers `general.aggregate.conflict` (409; a unique violation that persists: `general.aggregate.already-exists`). Do not catch `DbUpdateConcurrencyException` or retry by hand.
- Because the handler can run again, everything it does besides changing aggregates must be safe to repeat: an HTTP write carries an idempotency key derived from the operation; integration events go through the publisher (dropped with the failed attempt).
- The test of an invariant under load is one call: `var results = await Concurrently.SendAsync(app.Services, 10, _ => new Withdraw(accountId, 7));` then assert the invariant (the balance is never below zero).

## Events and messages

| Need | Write |
|---|---|
| React in this service to a domain event | a Wolverine handler (`public static class OrderCancelledHandler { public static Task Handle(OrderCancelledDomainEvent e, …) }`, name ends in `Handler`/`Consumer`) + `UseKotoInProcessMessaging(asm)`; it runs after the commit, retried by the Koto policy |
| Tell other services about a domain event | `DomainEventTranslator<TDomain, TIntegration>` — found whatever its name; `EventId` is derived (do not set it), `OccurredAt` comes from the domain event's data |
| Publish an integration event from a command | `await publisher.PublishAsync(new OrderPlacedV1(id) { OccurredAt = clock.GetUtcNow() }, ct);` — leaves with the commit, dropped by a rollback; needs a unit of work (`AddKotoEFCore` / `AddKotoMarten`) |
| A Wolverine handler without a database | return the integration event as a cascading message; the publisher needs a unit of work. A handler whose transaction Wolverine commits (`AutoApplyTransactions()`) uses the publisher as usual: the event leaves with Wolverine's commit |
| A domain event nobody reacts to | `[NotPublished]` on the record (otherwise the start fails with its name) |
| Kafka | `opts.UseKotoKafka(kafka, "orders", partitions: 12, asm).PublishIntegrationEvents(contracts)` — partitions ≥ the maximum number of consumer replicas; every contract has `public const string Topic`; an event of an aggregate overrides `protected override string? PartitionKey => OrderId.ToString();` to keep its order |
| Consume an integration event | derive from `IntegrationEventConsumerBase<TEvent>` in the infrastructure/host project and call the use case; it runs once per (consumer class, `EventId`) — renaming the class resets that; **throw** to retry, never `return` on a missing prerequisite; work that must happen once in the world also needs a unique business key in your own store |
| Production idempotency | `AddPostgresProcessedMessageStore(cs)` (the in-memory store stops the host outside `Development`) |

Domain events are published by `IUnitOfWork.CommitAsync`; in a Wolverine handler under `AutoApplyTransactions()` Koto's own scraper puts them into the same outbox. Never add Wolverine's `PublishDomainEventsFromEntityFrameworkCore` (the start refuses it). A Marten service: `AddKotoMarten(cs)` + `UseKotoInProcessMessaging`, **no** `UseKotoDurableOutbox`; `DaemonMode.HotCold` with several replicas; without Wolverine `AddKotoMartenWithoutOutbox`. Correlation and tracing need no wiring: `CorrelationContext.Current` (Koto.Application) follows the request through handlers, messages and HTTP calls; `AddKotoObservability()` exports spans `koto.command` / `koto.query` and metrics `koto.requests`, `koto.errors`.

## Calling another service

```csharp
public sealed class PaymentsClient(HttpClient http) : ServiceHttpClient(http), IPayments
{
    public Task<Result<PaymentId>> ChargeAsync(Guid orderId, decimal amount, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/charges") { Content = JsonContent.Create(new { orderId, amount }) }
            .WithIdempotencyKey($"order-{orderId}");             // from the operation: the same on every repeat
        return ReadResultAsync<PaymentId>(Http.SendAsync(request, ct), ct);   // pass the call, not the response
    }
}
```

Register with `AddServiceHttpClient<IPayments, PaymentsClient>("payments", baseUrl)`. Remote Koto errors arrive as `RemoteError`s with the remote code; non-Koto failures as `HttpErrors`: `general.remote.upstream-unavailable` (503), `-timeout` (504), `-failed` (502), `general.remote.rate-limited` (429). Timeouts, an open circuit and a refused connection are results as well — no `try/catch`. GET/HEAD/OPTIONS are retried; a write only with an idempotency key (the receiver must deduplicate by it). Defaults: 3 s an attempt, 10 s a call. Correlation is sent without wiring.

## Tests

```csharp
using Koto.Testing.Assertions;      // Should() for results and aggregates
using Koto.Testing.Architecture;    // Layers
using Koto.Testing.Catalog;         // ErrorCatalog, DomainMap
using Koto.Testing.Scenarios;       // Scenario
using Koto.Testing.Fakes;           // FakeRepository, in-memory persistence

[Fact]
public void An_order_cannot_be_cancelled_twice()
{
    var order = Order.Place(customer, lines, Noon).Should().BeSuccess().Which;
    order.Cancel("Changed my mind", Noon).Should().BeSuccess();

    order.Cancel("Again", Noon).Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId.Should().Be(order.Id);
}

// a handler with a fake repository standing in for your own interface
private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository;

[Fact]
public async Task Refuses_an_unknown_order()
{
    var result = await new CancelOrderHandler(new FakeOrders(), TimeProvider.System).HandleAsync(new CancelOrderCommand(Guid.NewGuid(), "Whatever"));

    result.Should().BeFailureWith<OrderNotFound>();
}

// the structure and behaviour of the service — seven one-line tests
[Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() => Layers.DomainShouldBePure(typeof(Order).Assembly);
[Fact] public void The_use_cases_know_no_infrastructure() => Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);
[Fact] public void The_domain_takes_the_time_as_a_parameter() => Layers.DomainShouldNotReadTheClock(typeof(Order).Assembly);
[Fact] public void Every_error_has_a_valid_and_unique_code() => ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void Every_error_is_named_by_a_test() => ErrorCatalog.ShouldBeCovered(typeof(ArchitectureTests).Assembly, typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void Every_error_reaches_clients_in_its_fullest_form() => ErrorCatalog.EnrichmentShouldBeComplete(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void The_domain_map_is_up_to_date() => DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);
```

Rules that interact (the order of refusals, two aggregates, a story of commands) go into a `Scenario` over the real pipeline — `samples/Shop/Shop.Tests/ShopScenarioTests.cs`:

```csharp
var services = new ServiceCollection()
    .AddKotoApplication(o => o.AddValidationBehavior().AddTransactionBehavior(), useCases)
    .AddKotoValidation(useCases)
    .AddKotoInMemoryPersistence()
    .AddScoped<IOrderRepository, Orders>()                   // Orders : InMemoryRepository<Order, OrderId>, IOrderRepository
    .AddSingleton<TimeProvider>(clock);
var shop = new Scenario(services.BuildServiceProvider());

var order = await shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 2)]));
await shop.Succeeds(new CancelOrderCommand(order, "Changed my mind"));
await shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again"));
```

`FakeRepository<TAgg, TId>` has `Add`, `Delete`, `GetByIdAsync` and `All`; add the extra queries of your interface in the derived class. `BeSuccess().Which` is the value; `HaveError<TError>()` when the error is not the first.

## Gotchas

- Auth: for `User.GetUserId()` with JWT set `options.MapInboundClaims = true` in `AddJwtBearer`. FastEndpoints endpoints are secure by default — `AllowAnonymous()` on public ones.
- `dotnet ef database update`: never `--no-build` — a stale model triggers a false `PendingModelChangesWarning`.
- A Wolverine handler of a domain event is found by its name (`*Handler` / `*Consumer`); a misnamed one leaves the event without a route, and the start fails naming the event. Translators are found whatever their name.
- A Kafka consumer lives in the infrastructure/host project (it is a Wolverine adapter) and calls the use case; the use-case assembly passes `Layers.ShouldNotReference(…, Layers.Infrastructure)`.
- Kafka: `UseKotoKafka` requires a consumer group and the partition count; contracts are raw JSON. `UseKotoKafka` turns on durable local queues, so the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- Consumer retries: inline 200 ms/1 s/3 s, then scheduled 10 s/30 s/60 s, then dead letter. **Throw** to retry; a silent `return` loses data forever.
- Pagination: `PagedList<T>` via `ToPagedListAsync` on an ordered query.
- A handler with nothing to `await` is not `async`: `return Task.FromResult<AppResult<Guid>>(order.Id.Value);`.
- `EnrichmentGuard` (Development) throws when a fuller typed error exists but a bare one reached the response; `ErrorCatalog.EnrichmentShouldBeComplete` finds the same at test time.
- Several replicas with scheduled jobs: `UseJobStore(conn)` (creates `qrtz_*` tables; `createSchema: false` with migrations); `JobId` is the job's key and unique; a batch job derives from `BatchJobBase<TItem>` with keyset paging (`FetchBatchAsync(after, …)`).
- Event sourcing: the domain project derives from `EventSourcedAggregateRoot<TId>` in `Koto.Domain` (it has a `Version`; do not declare your own) and does not reference `Koto.EventSourcing.Marten`.
