# Building a .NET service with Koto

Koto is pre-1.0 (**0.5.0-preview.10**): before writing code against a package, skim its README. The domain itself is in [domain-as-spec.md](domain-as-spec.md), errors and migration in [error-model.md](error-model.md); the compiled reference is `samples/Shop`.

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
| Messaging (Wolverine) | `Koto.Messaging.Wolverine` — `AddKotoWolverine`, publisher (through the outbox), `DomainEventTranslator<,>`, `DomainEventHandler<TEvent>`, `UseKotoInProcessMessaging`, `UseKotoKafka`, consumer bases with idempotency |
| Outbox and durable idempotency (PostgreSQL) | `Koto.Messaging.Wolverine.Postgres` — `UseKotoDurableOutbox(cs)`, `AddPostgresProcessedMessageStore(cs)` |
| Calling other services | `Koto.Infrastructure.Http` — `ServiceHttpClient` (envelope and transport failures → `Result<T>`), `RemoteError`, `HttpErrors`, retries of safe methods, `WithIdempotencyKey`, `X-Service-Key` auth |
| Logs/traces/metrics | `Koto.Observability` — `AddKotoObservability()` (Serilog + OpenTelemetry, Koto spans and metrics) |
| Cron/batch jobs | `Koto.Scheduling` — Quartz: `ScheduledJobBase`, `BatchJobBase<TItem>` (keyset), `UseJobStore` for several replicas |
| Tests (domain/unit) | `Koto.Testing` — `Should()` for results and aggregates (AwesomeAssertions), `Given.History`, `Layers`, `DomainEvents`, `ErrorCatalog`, `DomainMap`, `Scenario`, `FakeRepository`, in-memory persistence (tests only) |
| Tests (integration) | `Koto.Testing.Integration` — `Concurrently.SendAsync`, `HeaderTestAuthHandler` (+`AddHeaderTestAuthentication`/`WithTestUser`), `Eventually.AssertAsync`, `RawJsonKafkaProducer` |

## Namespaces (`using` lines agents guess wrong)

Most packages put everything in the namespace equal to the package id; the exceptions are listed in full.

| `using` | Brings |
|---|---|
| `Koto.Domain` | all of Koto.Domain: aggregates, `ValueObject`, `StronglyTypedId<T>`, `Result<T>`, `Result`, `Error`, `Errors`, `ErrorList<T>`, `DomainEvent`, `IDomainEvent`, `IHasDomainEvents`, `NotPublishedAttribute` |
| `Koto.Application` | all of Koto.Application: CQRS, `AppResult`, `EnrichedError`, `Envelope<T>`, `IRepository<,>`, `IEventSourcedRepository<,>`, `IUnitOfWork`, `INonTransactionalCommand`, `PagedList<T>`, `AddKotoApplication`, `ValidateKoto`, `ErrorHttpStatus`, `CorrelationContext`, `DomainEventJson`, integration contracts |
| `Koto.Validation` | `MustBeValueObject`, `MustBeValueObjectOrNull`, `MustBePresent`, `ListMustContainNumberOfItems`, `AddValidationBehavior`, `AddKotoValidation` |
| `Koto.Infrastructure.EFCore` | `KotoDbContext`, `Repository<TAgg,TId>`, `RepositoryContext`, `EfCoreUnitOfWork<TContext>`, `AddKotoEFCore`, `AddKotoEFCoreWithoutOutbox`, `ToPagedListAsync` |
| `Koto.Api.FastEndpoints` | `AddKotoApi`, `UseKotoApi`, `UseKotoFastEndpoints`, `MapKotoFastEndpoints` |
| `Koto.Api.FastEndpoints.Endpoints` | **`CommandEndpoint<…>`, `QueryEndpoint<…>`, `MappedCommandEndpoint<…>`, `MappedQueryEndpoint<…>`** — every endpoint file needs this one |
| `Koto.Api.FastEndpoints.Extensions` | `User.GetUserId()` and the other `ClaimsPrincipal` helpers |
| `Koto.Api.AspNetCore` | `AddKotoAspNetCore`, `UseKotoExceptionHandler`, `ToHttpResult`/`ToActionResult`, `KotoApiOptions`, `EnrichmentGuardMode` |
| `Koto.Infrastructure.Http` | `ServiceHttpClient`, `RemoteError`, `HttpErrors`, `AddServiceHttpClient`, `AddServiceKey`, `WithIdempotencyKey` |
| `Koto.Messaging.Wolverine` · `.Consuming` | `AddKotoWolverine`, `UseKotoKafka`, `UseKotoInProcessMessaging`, `DomainEventTranslator<,>`, `DomainEventHandler<TEvent>` · `IntegrationEventConsumerBase<T>`, `IntegrationCommandConsumerBase<T>`, `IProcessedMessageStore` |
| `Koto.Messaging.Wolverine.Postgres` | `UseKotoDurableOutbox`, `AddPostgresProcessedMessageStore` |
| `Koto.EventSourcing.Marten` · `.Projections` | `MartenEventSourcedRepository<,>`, `MartenUnitOfWork`, `AddKotoMarten`, `AddKotoMartenWithoutOutbox` · `InlineProjection<,>`, `AsyncProjection<,>` |
| `Koto.Observability` | `AddKotoObservability` |
| `Koto.Scheduling` | `ScheduledJobBase`, `BatchJobBase<TItem>`, `AddKotoScheduling` |
| `Koto.Testing.Assertions` · `.Aggregates` · `.Architecture` · `.Catalog` · `.Scenarios` · `.Fakes` | `Should()` · `Given.History<T>` · `Layers`, `DomainEvents` · `ErrorCatalog`, `DomainMap` · `Scenario` · `FakeRepository<,>`, `FakeIntegrationEventPublisher`, `InMemoryRepository<,>`, `InMemoryUnitOfWork`, `AddKotoInMemoryPersistence` |
| `Koto.Testing.Integration` | `Concurrently`, `HeaderTestAuthHandler`, `AddHeaderTestAuthentication`, `WithTestUser`, `Eventually`, `RawJsonKafkaProducer` |

Two name clashes: `Envelope` (Koto.Application and Wolverine) — consumers never name Wolverine's, a test creates `new global::Wolverine.Envelope(e)`; `ICommand` (Koto.Application and FastEndpoints) — put `using Koto.Application;` **after** a file-scoped `namespace`.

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

Folder per aggregate (`Orders/Order.cs`, `OrderErrors.cs`, `OrderEvents.cs`) — the recipe is [domain-as-spec.md](domain-as-spec.md). With EF Core add `private Order() { }` and give the properties `private set`.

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

Queries: `record GetOrderQuery(Guid OrderId) : IQuery<OrderDto>` + `IQueryHandler<GetOrderQuery, OrderDto>`; a missing order is `return new OrderNotFound(id);`, never `IQuery<OrderDto?>`. `TimeProvider.System` is registered by `AddKotoApplication` (yours wins).

`IOrderRepository : IRepository<Order, OrderId>` belongs to the **Application** project: `Task<TAgg?> GetByIdAsync(id, ct)` (the whole aggregate, `null` when missing), `void Add(agg)`, `void Delete(agg)` — never wrapped in `Result<>`.

A value the handler needs is parsed once, in the handler (`Email.Create(command.Email)` + `.ForField`). A validator is keyed by the command and checks what only the request needs; without constructor parameters it is a singleton (no state in fields):

```csharp
public sealed class PlaceOrderValidator : AbstractValidator<PlaceOrderCommand>
{
    public PlaceOrderValidator() =>
        RuleFor(command => command.Lines).MustBePresent();
}
```

Other rules: `MustBeValueObjectOrNull(Phone.Create)` for an optional value the handler does not parse; `Must(…)` always with `.WithErrorCode("shop.order.too-big")`.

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
- **Without Wolverine, events dispatched by you:** an `IUnitOfWork` of your own that calls `ClearDomainEvents()` before it saves — recipe in the Koto.Infrastructure.EFCore README.

The unit of work holds one database transaction for the whole handler: raw SQL in a handler (`ExecuteUpdateAsync`) commits, rolls back and is repeated with the command. Never call `db.SaveChangesAsync()` in a handler: change aggregates, `TransactionBehavior` commits (a save that would drop domain events throws).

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

Plain `CommandEndpoint<TCommand[, TResult]>` / `QueryEndpoint<TQuery, TResult>` when the request *is* the command; route and query-string values bind by name and are not required in the body; a command without properties needs no dummy one. Binding is strict (table in SKILL.md); a GET's query string is not checked that way — validate it. An endpoint configurator of the host runs after Koto's.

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

The host does not start while the wiring is wrong, and the message says what to write.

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

Without the generic host: `services.AddLogging()` with `AddLoggingBehavior()`, `provider.ValidateKoto()` after building, a scope per command.

## Concurrency and repeated commands

- A lost write race (token, serialization failure, deadlock, unique violation) rolls the command back — tracker, outbox, queued events, raw SQL — and `TransactionBehavior` repeats it in the same scope (`AddTransactionBehavior(maxAttempts: 3)`), then answers `general.aggregate.conflict` (409; a unique violation that persists: `general.aggregate.already-exists`). Nothing to catch.
- A hot aggregate shows in `koto.conflicts{koto.conflict.outcome=retried}` and `koto.conflict` span events; repeats are logged at `Debug`.
- A command sent from a Wolverine handler under `AutoApplyTransactions()` joins Wolverine's transaction: Wolverine commits, and its retry policies handle a conflict.
- An invariant under load: `var results = await Concurrently.SendAsync(app.Services, 10, _ => new Withdraw(accountId, 7));`, then assert it.

## Events and messages

| Need | Write |
|---|---|
| Change another aggregate in this service | `DomainEventHandler<TEvent>` (`Then` → command, `IfRefused` → compensation) — [recipe](domain-as-spec.md#a-rule-over-two-aggregates) |
| Other in-process reaction | a Wolverine handler (name ends in `Handler`/`Consumer`) + `UseKotoInProcessMessaging(asm)`; it may take `ICqrsDispatcher`; runs after the commit, retried |
| Tell other services about a domain event | `DomainEventTranslator<TDomain, TIntegration>` — any name; `EventId` is derived, `OccurredAt` from the event's data |
| Publish from a command | `await publisher.PublishAsync(new OrderPlacedV1(id) { OccurredAt = clock.GetUtcNow() }, ct);` — leaves with the commit, dropped by a rollback |
| A Wolverine handler without a database | return the integration event as a cascading message |
| A domain event nobody reacts to | `[NotPublished]` (events of event-sourced aggregates need nothing) |
| Kafka | `opts.UseKotoKafka(kafka, "orders", partitions: 12, asm).PublishIntegrationEvents(contracts)` — partitions ≥ consumer replicas; every contract has `public const string Topic`; an aggregate's event overrides `protected override string? PartitionKey => OrderId.ToString();` |
| Consume an integration event | `IntegrationEventConsumerBase<TEvent>` in the infrastructure/host project, calling the use case; once per (consumer class, `EventId`); **throw** to retry, never `return` on a missing prerequisite |
| Production idempotency | `AddPostgresProcessedMessageStore(cs)` (table `koto.consumed_messages`) |

A consumer is exactly-once against the database when its work commits in Wolverine's transaction (`AutoApplyTransactions()` / `[Transactional]`, EF Core, store in the same database); through the dispatcher, with Marten or with an external call it is at-least-once — give the work a unique business key. The correlation travels in the `correlation-id` header (`CorrelationContext.Current`), not in the event.

Domain events are published by the unit of work's commit (Koto's own scraper under `AutoApplyTransactions()`); never add Wolverine's `PublishDomainEventsFromEntityFrameworkCore`. Wolverine's JSON is configured by `UseKotoInProcessMessaging` so value objects in events come back from the durable queue; a later `UseSystemTextJsonForSerialization(json => …)` calls `DomainEventJson.Configure(json)` itself. Marten: `AddKotoMarten(cs)` + `UseKotoInProcessMessaging`, **no** `UseKotoDurableOutbox`; `DaemonMode.HotCold` with several replicas. `AddKotoObservability()` exports `koto.command` / `koto.query` spans and `koto.requests`, `koto.errors`, `koto.conflicts`, `koto.domain_events.handled`.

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

`AddServiceHttpClient<IPayments, PaymentsClient>("payments", baseUrl)`. Remote Koto errors arrive as `RemoteError`s with the remote code; anything else as `HttpErrors`: `general.remote.upstream-unavailable` (503), `-timeout` (504), `-failed` (502, also a 400/422 without an envelope — its body stays in the log), `general.remote.rate-limited` (429). Timeouts and refused connections are results — no `try/catch`. GET/HEAD/OPTIONS are retried; a write only with an idempotency key. Defaults: 3 s an attempt, 10 s a call.

## Tests

Domain tests and the eight one-line tests: [domain-as-spec.md](domain-as-spec.md#tests-the-rules-as-sentences). A handler with a fake for your own interface:

```csharp
private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository;   // Koto.Testing.Fakes

var result = await new CancelOrderHandler(new FakeOrders(), TimeProvider.System).HandleAsync(new CancelOrderCommand(Guid.NewGuid(), "Whatever"));
result.Should().BeFailureWith<OrderNotFound>();
```

A `Scenario` over the real pipeline — `samples/Shop/Shop.Tests/ShopScenarioTests.cs`. The in-memory storage behaves like a database (a copy per unit of work, a version check at commit, nothing left by a rollback); it is a test package — `Shop.Api` has its own:

```csharp
var services = new ServiceCollection()
    .AddKotoApplication(o => o.AddValidationBehavior().AddTransactionBehavior(), useCases)
    .AddKotoValidation(useCases)
    .AddKotoInMemoryPersistence()
    .AddScoped<IOrderRepository, Orders>()     // sealed class Orders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository;
    .AddSingleton<TimeProvider>(clock);
var shop = new Scenario(services.BuildServiceProvider());

var order = await shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 2)]));
await shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again"));
```

## Gotchas

- Auth: with JWT set `options.MapInboundClaims = true` for `User.GetUserId()`. FastEndpoints endpoints are secure by default — `AllowAnonymous()` on public ones.
- `dotnet ef database update`: never `--no-build` (a stale model gives a false `PendingModelChangesWarning`).
- A Kafka consumer lives in the infrastructure/host project; `UseKotoKafka` turns on durable local queues, so the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- Consumer retries: 200 ms/1 s/3 s inline, then 10 s/30 s/60 s scheduled, then dead letter.
- A handler with nothing to `await` is not `async`: `return Task.FromResult<AppResult<Guid>>(order.Id.Value);`.
- Several replicas with scheduled jobs: `UseJobStore(conn)`; `JobId` is unique; `BatchJobBase<TItem>` pages by keyset (`FetchBatchAsync(after, …)`).
- Event sourcing: the domain project derives from `EventSourcedAggregateRoot<TId>` in `Koto.Domain` (it has a `Version`; do not declare your own) and does not reference `Koto.EventSourcing.Marten`.
