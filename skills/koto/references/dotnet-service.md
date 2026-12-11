# Building a .NET service with Koto

Koto is pre-1.0 (**0.5.0-preview.10**): skim a package's README before using it. The domain itself is in [domain-as-spec.md](domain-as-spec.md), errors and migration in [error-model.md](error-model.md); the compiled reference is `samples/Shop`.

## Package selection

The types each package brings are in the namespace table below.

| Layer / need | Package |
|---|---|
| Domain model (always) | `Koto.Domain` — zero deps; carries the analyzers KOTO001–008 |
| Application layer (always) | `Koto.Application` — CQRS, domain event handlers, results, ports, start-up checks |
| Request validation | `Koto.Validation` — FluentValidation v12 extensions and the behavior |
| State-based persistence | `Koto.Infrastructure.EFCore` — `KotoDbContext` (concurrency token, aggregate loading check), repositories, unit of work, with or without the Wolverine outbox |
| Event sourcing (storage) | `Koto.EventSourcing.Marten` — implements `IEventSourcedRepository<,>`, `MartenUnitOfWork`, projections |
| HTTP API (FastEndpoints) | `Koto.Api.FastEndpoints` — base endpoints; pulls in `Koto.Api.AspNetCore` and `Koto.Validation` |
| HTTP API (Minimal API / MVC) | `Koto.Api.AspNetCore` — `ToHttpResult()` / `ToActionResult()`, status classes, error responses, `EnrichmentGuard` |
| Messaging (Wolverine) | `Koto.Messaging.Wolverine` — publisher (through the outbox), in-process and Kafka wiring, consumer bases |
| Outbox and durable idempotency (PostgreSQL) | `Koto.Messaging.Wolverine.Postgres` |
| Calling other services | `Koto.Infrastructure.Http` — `ServiceHttpClient` (answers and transport failures → `Result<T>`), retries of safe methods, `X-Service-Key` auth |
| Logs/traces/metrics | `Koto.Observability` — `AddKotoObservability()` (Serilog + OpenTelemetry) |
| Cron/batch jobs | `Koto.Scheduling` — Quartz, keyset batches, `UseJobStore` for several replicas |
| Tests (domain/unit) | `Koto.Testing` — assertions, one-line tests, `DomainMap`, `Scenario`, in-memory persistence (tests only) |
| Tests (integration) | `Koto.Testing.Integration` — `Concurrently`, test auth, `Eventually`, `RawJsonKafkaProducer` |

## Namespaces (`using` lines agents guess wrong)

Most packages put everything in the namespace equal to the package id; the exceptions are listed in full.

| `using` | Brings |
|---|---|
| `Koto.Domain` | all of Koto.Domain: aggregates, `ValueObject`, `StronglyTypedId<T>`, `Result<T>`, `Result`, `Error`, `Errors`, `ErrorList<T>`, `DomainEvent`, `IDomainEvent`, `IHasDomainEvents`, `NoHandlerAttribute` |
| `Koto.Application` | all of Koto.Application: CQRS, `IDomainEventHandler<T>`, `AppResult`, `EnrichedError`, `Envelope<T>`, `IRepository<,>`, `IEventSourcedRepository<,>`, `IUnitOfWork`, `INonTransactionalCommand`, `PagedList<T>`, `AddKotoApplication`, `ValidateKoto`, `ErrorHttpStatus`, `CorrelationContext`, integration contracts |
| `Koto.Validation` | `MustBeValueObject`, `MustBeValueObjectOrNull`, `ListMustContainNumberOfItems`, `AddValidationBehavior`, `AddKotoValidation` |
| `Koto.Infrastructure.EFCore` | `KotoDbContext`, `Repository<TAgg,TId>`, `RepositoryContext`, `EfCoreUnitOfWork<TContext>`, `AddKotoEFCore`, `AddKotoEFCoreWithoutOutbox`, `ToPagedListAsync` |
| `Koto.Api.FastEndpoints` | `AddKotoApi`, `UseKotoApi`, `UseKotoFastEndpoints`, `MapKotoFastEndpoints` |
| `Koto.Api.FastEndpoints.Endpoints` | **`CommandEndpoint<…>`, `QueryEndpoint<…>`, `MappedCommandEndpoint<…>`, `MappedQueryEndpoint<…>`** — every endpoint file needs this one |
| `Koto.Api.FastEndpoints.Extensions` | `User.GetUserId()` and the other `ClaimsPrincipal` helpers |
| `Koto.Api.AspNetCore` | `AddKotoAspNetCore`, `UseKotoErrorResponses`, `ToHttpResult`/`ToActionResult`, `KotoApiOptions`, `EnrichmentGuardMode` |
| `Koto.Infrastructure.Http` | `ServiceHttpClient`, `RemoteError`, `HttpErrors`, `AddServiceHttpClient`, `AddServiceKey`, `WithIdempotencyKey` |
| `Koto.Messaging.Wolverine` · `.Consuming` | `AddKotoWolverine`, `UseKotoKafka`, `UseKotoInProcessMessaging` · `IntegrationEventConsumerBase<T>`, `IntegrationCommandConsumerBase<T>`, `IProcessedMessageStore` |
| `Koto.Messaging.Wolverine.Postgres` | `UseKotoDurableOutbox`, `AddPostgresProcessedMessageStore` |
| `Koto.EventSourcing.Marten` · `.Projections` | `MartenEventSourcedRepository<,>`, `MartenUnitOfWork`, `AddKotoMarten`, `AddKotoMartenWithoutOutbox` · `InlineProjection<,>`, `AsyncProjection<,>` |
| `Koto.Observability` | `AddKotoObservability` |
| `Koto.Scheduling` | `ScheduledJobBase`, `BatchJobBase<TItem>`, `AddKotoScheduling` |
| `Koto.Testing.Assertions` · `.Aggregates` · `.Architecture` · `.Catalog` · `.Scenarios` · `.Fakes` | `Should()` · `Given.History<T>` · `Layers`, `ResultShapes` · `ErrorCatalog`, `DomainMap` · `Scenario` · `FakeRepository<,>`, `FakeIntegrationEventPublisher`, `InMemoryRepository<,>`, `InMemoryUnitOfWork`, `AddKotoInMemoryPersistence` |
| `Koto.Testing.Integration` | `Concurrently`, `HeaderTestAuthHandler`, `AddHeaderTestAuthentication`, `WithTestUser`, `Eventually`, `RawJsonKafkaProducer` |

Two name clashes: `Envelope` (Koto.Application and Wolverine) — consumers never name Wolverine's, a test creates `new global::Wolverine.Envelope(e)`; `ICommand` (Koto.Application and FastEndpoints) — put `using Koto.Application;` **after** a file-scoped `namespace`.

## Scaffold recipe (clean architecture, 4 projects)

No `dotnet new` template — scaffold by hand.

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

```

Queries: `record GetOrderQuery(Guid OrderId) : IQuery<OrderDto>` + `IQueryHandler<GetOrderQuery, OrderDto>`; a missing order is `return new OrderNotFound(id);`, never `IQuery<OrderDto?>`. `TimeProvider.System` is registered by `AddKotoApplication` (yours wins).

`IOrderRepository : IRepository<Order, OrderId>` belongs to the **Application** project: `Task<TAgg?> GetByIdAsync(id, ct)` (the whole aggregate, `null` when missing), `void Add(agg)`, `void Delete(agg)` — never wrapped in `Result<>`.

A value the domain checks is parsed once, in the handler (`Email.Create(command.Email)` + `.ForField`). A validator, keyed by the command or query, is only for what never reaches the domain — the paging or the filter of a query; without constructor parameters it is a singleton (no state in fields):

<!-- snippet:koto/validator -->
```csharp
public sealed class FindOrdersValidator : AbstractValidator<FindOrdersQuery>
{
    public const int MaxPageSize = 100;

    public FindOrdersValidator()
    {
        RuleFor(query => query.Page).GreaterThanOrEqualTo(1);
        RuleFor(query => query.PageSize).InclusiveBetween(1, MaxPageSize);
    }
}
```
<!-- /snippet -->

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

- **With Wolverine** (integration events, Kafka): `AddKotoEFCore<OrderDbContext>(o => o.UseNpgsql(conn))` — context, `RepositoryContext`, `IRepository<,>`, `IUnitOfWork` (`EfCoreUnitOfWork<TContext>`, TryAdd) and the outbox; plus `UseKotoDurableOutbox(conn)` in `UseWolverine` (Program.cs below).
- **Without Wolverine:** `AddKotoEFCoreWithoutOutbox<OrderDbContext>(o => o.UseNpgsql(conn))`. Domain events work the same; publishing an integration event throws at commit — the cue to add Wolverine.
- A unit of work of your own calls `DomainEventDispatcher.DispatchAsync` in its commit — recipe in the Koto.Infrastructure.EFCore README.

The unit of work holds one database transaction for the whole handler and its domain event handlers: raw SQL commits, rolls back and is repeated with the command; a read inside the command goes through the command's own `DbContext` (`db.Database.GetDbConnection()`), never a second connection (`KOTO008`). Never call `db.SaveChangesAsync()` in a handler: change aggregates, `TransactionBehavior` commits.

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

Plain `CommandEndpoint<TCommand[, TResult]>` / `QueryEndpoint<TQuery, TResult>` when the request *is* the command; route and query-string values bind by name and are not required in the body; a command without properties needs no dummy one. Binding is strict (table in SKILL.md); a request without a body (a GET) is bound from the route and the query string the same way. A success answers the result (200) or 204, a refusal the envelope. An endpoint configurator of the host runs after Koto's.

### Program.cs

```csharp
builder.Services.AddKotoApi();                       // refusals as the envelope, status classes, correlation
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
    opts.UseKotoInProcessMessaging(typeof(PlaceOrderHandler).Assembly);             // Wolverine handlers and consumers
});

var app = builder.Build();
app.UseKotoApi();                                    // correlation + error responses (exceptions, 401/403/404/405/415/429)
app.UseKotoFastEndpoints();                          // instead of UseFastEndpoints()
```

A wrong wiring stops the start with a message that says what to write.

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

Without the generic host: `services.AddLogging()`, `provider.ValidateKoto()` after building.

## Concurrency and repeated commands

- A lost write race (token, serialization failure, deadlock, unique violation) rolls the command back — tracker, outbox, queued events, raw SQL — and `TransactionBehavior` repeats it in the same scope (`AddTransactionBehavior(maxAttempts: 3)`), then answers `general.aggregate.conflict` (409; a unique violation that persists: `general.aggregate.already-exists`). Nothing to catch.
- A hot aggregate shows in `koto.conflicts{koto.conflict.outcome=retried}` and `koto.conflict` span events; repeats are logged at `Debug`.
- `AddTransactionBehavior(maxAttempts: 3, slowTransaction: TimeSpan.FromMilliseconds(500))` — the defaults.

## Events and messages

| Need | Write |
|---|---|
| Change another aggregate in this service | `IDomainEventHandler<TEvent>`, in the command's transaction — [recipe](domain-as-spec.md#a-rule-over-two-aggregates) |
| Tell other services about a domain event | a domain event handler that calls `publisher.PublishAsync(new OrderPlacedV1 { … OccurredAt = clock.GetUtcNow() }, ct)` — leaves with the commit, dropped by a rollback |
| A domain event nobody reacts to | `[NoHandler]` |
| Work on a Wolverine message (in-process, Kafka) | a Wolverine handler + `UseKotoInProcessMessaging(asm)` that sends a command through `ICqrsDispatcher`; it takes no storage |
| Kafka | `opts.UseKotoKafka(kafka, "orders", partitions: 12, asm).PublishIntegrationEvents(contracts)` — partitions ≥ consumer replicas; every contract has `public const string Topic`; an aggregate's event overrides `protected override string? PartitionKey => OrderId.ToString();` |
| Consume an integration event | `IntegrationEventConsumerBase<TEvent>` in the infrastructure/host project (below) |
| Work after the commit (a letter, a cache entry) | an integration event the service consumes itself — the normal road. It waits in the store across deployments, so it is versioned. Outside the contract assemblies it never reaches Kafka; with no consumer it is dropped silently |
| Retries for an outside system (SMTP) | in the Wolverine handler, over Koto's policy: `public static void Configure(HandlerChain chain) => chain.OnException<SmtpException>().ScheduleRetry(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)).Then.MoveToErrorQueue();`. Dead letters: `IMessageStore.DeadLetters` (`QueryAsync`, `ReplayMatchingAsync`) or `dotnet run -- storage replay` with `return await app.RunJasperFxCommands(args);` |
| Production idempotency | `AddPostgresProcessedMessageStore(cs)` (table `koto.consumed_messages`) |

```csharp
public sealed class PaymentConsumer(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PaymentProcessed>> logger)
    : IntegrationEventConsumerBase<PaymentProcessed>(dispatcher, store, logger)
{
    protected override ICommandBase ToCommand(PaymentProcessed payment) => new MarkOrderPaidCommand(payment.OrderId);

    protected override bool IsTooEarly(IReadOnlyList<Error> errors) => errors.Any(e => e is OrderNotFound);   // optional
}
```

Once per (consumer class, `EventId`); the mark commits in the command's transaction. A refusal is an answer: marked,
logged at `Warning` — except `general.aggregate.conflict` and what `IsTooEarly` recognises: retried, then dead letter.
The correlation travels in the `correlation-id` header (`CorrelationContext.Current`).

Marten: `AddKotoMarten(cs)` + `UseKotoInProcessMessaging`, **no** `UseKotoDurableOutbox`; `DaemonMode.HotCold` with
several replicas. Outside `Development` Marten checks the schema on start instead of changing it: migrate it, or
`AddKotoMarten(cs).ApplyAllDatabaseChangesOnStartup()`. The library's own tables create themselves (the user may create tables). `AddKotoObservability()` exports `koto.command` / `koto.query`
spans and `koto.requests`, `koto.errors`, `koto.conflicts`, `koto.transaction.duration`.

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

`AddServiceHttpClient<IPayments, PaymentsClient>("payments", baseUrl)`. A success is read bare or from the old envelope. Remote Koto refusals arrive as `RemoteError`s with the remote code — except answers no endpoint wrote (a remote 401, 403, unknown route, 405, 415, 500), which map by status; anything else as `HttpErrors`: `general.remote.upstream-unavailable` (503), `-timeout` (504), `-failed` (502, also a 400/422 without an envelope — its body stays in the log), `general.remote.rate-limited` (429). Timeouts and refused connections are results — no `try/catch`. GET/HEAD/OPTIONS are retried; a write only with an idempotency key. Defaults: 3 s an attempt, 10 s a call.

## Tests

Domain tests and the eight one-line tests: [domain-as-spec.md](domain-as-spec.md#tests-the-rules-as-sentences). A handler with a fake for your own interface:

```csharp
private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository { /* the interface's own queries */ }

var result = await new CancelOrderHandler(new FakeOrders(), TimeProvider.System).HandleAsync(new CancelOrderCommand(Guid.NewGuid(), "Whatever"));
result.Should().BeFailureWith<OrderNotFound>();
```

A `Scenario` over the real pipeline — `samples/Shop/Shop.Tests/ShopScenarioTests.cs`. The in-memory storage behaves like a database (a copy per unit of work, a version check at commit, nothing left by a rollback, domain event handlers in the commit); a repository's own query is `Where(predicate)`:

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
- `dotnet ef database update`: never `--no-build` (a stale model gives a false warning).
- A Kafka consumer lives in the infrastructure/host project; `UseKotoKafka` turns on durable local queues, so the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- A handler with nothing to `await` is not `async`: `return Task.FromResult(Decide(command));` over a synchronous `Decide`.
- Several replicas with scheduled jobs: `UseJobStore(conn)`; `JobId` is unique; `BatchJobBase<TItem>` pages by keyset (`FetchBatchAsync(after, …)`).
- Event sourcing: derive from `EventSourcedAggregateRoot<TId>` (`Koto.Domain`; it has a `Version` — declare none); the domain does not reference `Koto.EventSourcing.Marten`.
