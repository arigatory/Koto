# Building a .NET service with Koto

Koto is pre-1.0 (**0.5.0-preview.10**): skim a package's README before using it. The domain is in [domain-as-spec.md](domain-as-spec.md), errors in [error-model.md](error-model.md); the compiled reference is `samples/Shop`.

## Packages and namespaces

One package per need, named by it (`Koto.Infrastructure.EFCore`, `Koto.Messaging.Wolverine.Postgres` for the outbox and
durable idempotency, `Koto.Scheduling` for Quartz jobs); the domain project references only `Koto.Domain`, which carries
the analyzers; `Koto.Testing*` only tests. Most packages put everything in the namespace equal to the package id; the
`using` lines agents guess wrong:

| `using` | Brings |
|---|---|
| `Koto.Domain` | all of it: aggregates, `ValueObject`, `StronglyTypedId<T>`, `Result<T>`, `Error`, `Errors`, `DomainEvent`, `NoHandlerAttribute`, `Outcome` |
| `Koto.Application` | all of it: CQRS, `IDomainEventHandler<T>`, `AppResult`, `Envelope<T>`, `IRepository<,>`, `IUnitOfWork`, `PagedList<T>`, `ErrorHttpStatus`, `CorrelationContext`, integration contracts |
| `Koto.Infrastructure.EFCore` | `KotoDbContext`, `Repository<TAgg,TId>`, `RepositoryContext`, `EfCoreUnitOfWork<TContext>`, `AddKotoEFCore`, `AddKotoEFCoreWithoutOutbox`, `ToPagedListAsync` |
| `Koto.Api.FastEndpoints` | `AddKotoApi`, `UseKotoApi`, `UseKotoFastEndpoints`, `MapKotoFastEndpoints` |
| `Koto.Api.FastEndpoints.Endpoints` | **`CommandEndpoint<…>`, `QueryEndpoint<…>`, `MappedCommandEndpoint<…>`, `MappedQueryEndpoint<…>`** — every endpoint file needs this one |
| `Koto.Api.FastEndpoints.Extensions` | `User.GetUserId()` and the other `ClaimsPrincipal` helpers |
| `Koto.Api.AspNetCore` | `AddKotoAspNetCore`, `UseKotoErrorResponses`, `ToHttpResult`/`ToActionResult`, `NoBody`, `KotoApiOptions`, `EnrichmentGuardMode` |
| `Koto.Validation` | `AddKotoValidation`, `MustBeValueObjectOrNull`, `MustBePresent`, `MustBeValueObject` |
| `Koto.Observability` | `AddKotoObservability` — on the builder (`builder.AddKotoObservability()`), not on `builder.Services` |
| `Koto.Infrastructure.Http` | `ServiceHttpClient`, `RemoteError`, `HttpErrors`, `AddServiceHttpClient`, `AddServiceKey`, `WithIdempotencyKey` |
| `Koto.Messaging.Wolverine` · `.Consuming` | `AddKotoWolverine`, `UseKotoKafka`, `UseKotoInProcessMessaging` · `IntegrationEventConsumerBase<T>`, `IntegrationCommandConsumerBase<T>`, `IProcessedMessageStore` |
| `Koto.Messaging.Wolverine.Postgres` | `UseKotoDurableOutbox`, `AddPostgresProcessedMessageStore` |
| `Koto.EventSourcing.Marten` · `.Projections` | `MartenEventSourcedRepository<,>`, `MartenUnitOfWork`, `AddKotoMarten`, `AddKotoMartenWithoutOutbox` · `InlineProjection<,>`, `AsyncProjection<,>` |
| `Koto.Testing.Assertions` · `.Aggregates` · `.Architecture` · `.Catalog` · `.Scenarios` · `.Fakes` | `Should()` · `Given.History<T>` · `Layers`, `ResultShapes` · `ErrorCatalog`, `DomainMap` · `Scenario` · `InMemoryRepository<,>`, `InMemoryUnitOfWork`, `InMemoryStore`, `AddKotoInMemoryPersistence` |
| `Koto.Testing.Integration` | `Concurrently`, `AddHeaderTestAuthentication`, `WithTestUser`, `CompileWolverineHandlersOnStart`, `BeRefusalWith<T>`, `Eventually`, `RawJsonKafkaProducer` |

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

Versions of the others: the Npgsql provider of EF Core `10.*`, `FastEndpoints` `5.*` (a newer major does not
build against Koto), `AwesomeAssertions` 9.4.0 or later (older: `NU1605`).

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

Queries: `record GetOrderQuery(Guid OrderId) : IQuery<OrderDto>` + its `IQueryHandler<,>`; a missing order is a refusal, never
`IQuery<OrderDto?>`. `TimeProvider.System` is registered by `AddKotoApplication`. `IOrderRepository : IRepository<Order, OrderId>`
is an **Application** port: `GetByIdAsync` (the whole aggregate or `null`), `Add`, `Delete`, never wrapped in `Result<>`.

A validator (`AbstractValidator<FindOrdersQuery>`) is only for what never reaches the domain — paging and filters of a
query; `MustBeValueObjectOrNull(Phone.Create)` for an optional value the handler does not parse; `Must(…)` always with
`.WithErrorCode("shop.order.too-big")`.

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

Create your tables with EF Core migrations (`dotnet ef migrations add`, `database update`), not EnsureCreated(): it
does nothing in a database that already has tables, and Koto's and Wolverine's create themselves on start.

`KotoDbContext` applies strongly-typed-id converters, gives every aggregate a concurrency token (`xmin` on PostgreSQL; a `Version` column elsewhere — add a migration) and refuses a model where a part of an aggregate would not load with its root. Another aggregate is referenced by its id. `HasNoConcurrencyCheck()` only where the last writer should win on purpose.

Registration:

- **With Wolverine** (integration events, Kafka): `AddKotoEFCore<OrderDbContext>(o => o.UseNpgsql(conn))` — context, repositories, `IUnitOfWork`, the outbox; plus `UseKotoDurableOutbox(conn)` in `UseWolverine`.
- **Without Wolverine:** `AddKotoEFCoreWithoutOutbox<OrderDbContext>(…)`; publishing an integration event throws at commit.
- A unit of work of your own: `CommandTransaction.EnsureTheCommandCommits()` first in `CommitAsync`, then `DomainEventDispatcher.DispatchAsync` — recipe in the Koto.Application README, "A unit of work of your own".

One database transaction holds the whole handler and its domain event handlers: raw SQL commits, rolls back and repeats with the command; a read goes through the command's own `DbContext` (`db.Database.GetDbConnection()`). Change aggregates and return: `TransactionBehavior` commits. A failed commit rolls back and forgets the attempt.

A value object read from a column: the converter is an expression tree, so it calls a method that checks the result and
throws on broken data (recipe: the Koto.Infrastructure.EFCore README). Tightening a value's rule makes old rows
unreadable: migrate the data before you release it.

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

Plain `CommandEndpoint<TCommand[, TResult]>` / `QueryEndpoint<TQuery, TResult>` when the request *is* the command; route and query-string values bind by name and are not required in the body; a command without properties needs no dummy one. Binding is strict (table in SKILL.md), with or without a body. A success answers the result (200) or 204, a refusal the envelope. An endpoint configurator of the host runs after Koto's.

**Steps around the command** (every command endpoint): `CheckAsync(command, ct)` before it — a refusal is the answer (a
rate limit); `AfterAsync(command, result, ct)` after the commit, success or refusal, its exception only logged. What
`CheckAsync` took and must give back goes to `HttpContext.Response.RegisterForDispose(…)`. A step holds one call with no
consequence for the database — never a sequence of commands or anything that must survive a crash (that is a saga:
[sagas-and-outcomes.md](sagas-and-outcomes.md)).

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

The same use cases, pipeline and checks: `Host.CreateApplicationBuilder`, the `AddKoto…` lines above without the API ones,
`builder.UseWolverine(…)` for the outbox. A background service opens one scope per command:

```csharp
await using var scope = scopes.CreateAsyncScope();
var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new ScanParcelCommand(scan.ParcelId, scan.At), stop);
```

Without the generic host: `services.AddLogging()`, `provider.ValidateKoto()` after building.

## Concurrency and repeated commands

- A lost write race (token, serialization failure, deadlock, unique violation, lock timeout) rolls the whole attempt back,
  and `TransactionBehavior` repeats the command (`AddTransactionBehavior(maxAttempts: 5)`), then answers
  `general.aggregate.conflict` (a persisting unique violation: `general.aggregate.already-exists`). Nothing to catch.
- Aggregates that other commands change at the same time: do not raise the attempts, lock them
  ([recipe](domain-as-spec.md#a-rule-over-two-aggregates)). Warning 1104 (gave up; for a duplicate it names the unique constraint) and 1103 (waited for a row) say so;
  `koto.conflicts` counts. Marten logs its own `Error` lines for a lost race (`Marten.IDocumentStore`): do not alert on them.

## Events and messages

| Need | Write |
|---|---|
| Tell other services about a domain event | a domain event handler that calls `publisher.PublishAsync(new OrderPlacedV1 { … OccurredAt = clock.GetUtcNow() }, ct)` — leaves with the commit, dropped by a rollback |
| Work on a Wolverine message (in-process, Kafka) | a Wolverine handler + `UseKotoInProcessMessaging(asm)` that sends a command through `ICqrsDispatcher`; it takes no storage |
| Kafka | `opts.UseKotoKafka(kafka, "orders", partitions: 12, asm).PublishIntegrationEvents(contracts)` — partitions ≥ consumer replicas; every contract has `public const string Topic`; an aggregate's event overrides `protected override string? PartitionKey => OrderId.ToString();` |
| Consume an integration event | `IntegrationEventConsumerBase<TEvent>` in the infrastructure/host project (below) |
| A command needs to call another system and record the result (hold money in a wallet) | [sagas-and-outcomes.md](sagas-and-outcomes.md) |
| Work after the commit (a letter, a cache entry) | an integration event the service consumes itself. It waits in the store across deployments, so it is versioned; outside the contract assemblies it never reaches Kafka |
| Retries for an outside system (SMTP) | `opts.Policies.OnException<SmtpException>()…` anywhere (Koto's catch-all policy applies last), or for one handler `public static void Configure(HandlerChain chain) => chain.OnException<SmtpException>().ScheduleRetry(TimeSpan.FromMinutes(1)).Then.MoveToErrorQueue();`. Dead letters: `IMessageStore.DeadLetters` (`QueryAsync`, `ReplayMatchingAsync`) or `dotnet run -- storage replay` with `return await app.RunJasperFxCommands(args);` |
| Production idempotency | `AddPostgresProcessedMessageStore(cs)` (table `koto.consumed_messages`) |

```csharp
public sealed class PaymentConsumer(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PaymentProcessed>> logger)
    : IntegrationEventConsumerBase<PaymentProcessed>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(PaymentProcessed payment, CancellationToken ct) =>
        new(new MarkOrderPaidCommand(payment.OrderId));

    protected override bool IsTooEarly(IReadOnlyList<Error> errors) => errors.Any(e => e is OrderNotFound);   // optional
}
```

Once per (consumer class, `EventId`). A refusal is an answer: marked, logged at `Warning` — except
`general.aggregate.conflict` and what `IsTooEarly` recognises, which are retried. A failed attempt is one line (2014, or
2015 under `AddLoggingBehavior`) that leaves what follows to the retry policy: by default retries, then dead letter.
The correlation travels in the `correlation-id` header (`CorrelationContext.Current`).

**One message, one command, one commit.** The mark is written only in the transaction of an attempt of the command
`ToCommandAsync` returned; any other commit in the consumer's flow throws — a command sent instead of returned, a second
command, a behavior before `AddTransactionBehavior()` that commits in a scope of its own, a consumer handled inline from
`ToCommandAsync`. Instead: an audit row is written by a domain event handler; a command that must follow is the next
message (an integration event); what must survive a refusal is the command's outcome.

Wolverine keeps a handled message in `wolverine_incoming_envelopes` for 5 minutes with `status = 'Handled'`: the queue is
empty when no row has `status <> 'Handled'`.

How long a message waits after a process dies, and the mode for one replica: [sagas-and-outcomes.md](sagas-and-outcomes.md#after-a-crash).

Marten: `AddKotoMarten(cs, opts => opts.Schema.For<Receipt>())` (every stored document type) + `UseKotoInProcessMessaging`,
**no** `UseKotoDurableOutbox`; `DaemonMode.HotCold` with several replicas. Outside `Development` it checks the schema on
start: migrate it, or `.ApplyAllDatabaseChangesOnStartup()`. The library's own tables create themselves (the user may
create tables). `AddKotoObservability()` exports spans and `koto.requests`, `koto.errors`, `koto.conflicts`,
`koto.transaction.duration`, `koto.transaction.http_calls`.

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

`AddServiceHttpClient<IPayments, PaymentsClient>("payments", baseUrl)`, a constructor parameter anywhere. Timeouts and other failures are results, no `try/catch`: a remote Koto refusal is a `RemoteError` with the remote code,
everything else a `general.remote.*` error (the table is in the Koto.Infrastructure.Http README). GET/HEAD/OPTIONS are
retried; a write only with an idempotency key. 3 s an attempt, 10 s a call.

## Tests

Domain tests and the eight one-line tests: [domain-as-spec.md](domain-as-spec.md#tests-the-rules-as-sentences). `Should()` needs `using Koto.Testing.Assertions;` for results and aggregates, `using AwesomeAssertions;` for plain values. A handler over the in-memory storage:

Derive a repository from `InMemoryRepository<Order, OrderId>` (its queries: `Where(predicate)`). A handler test commits
like the transaction would: `new InMemoryUnitOfWork(store)` per step, then `CommitAsync()`, and reads through another unit
of work (`samples/Shop/Shop.Tests/CancelOrderTests.cs`). Integration events leave with the commit into `store.Published`.

A `Scenario` over the real pipeline — `samples/Shop/Shop.Tests/ShopScenarioTests.cs`. The in-memory storage behaves like a database (a copy per unit of work, a version check, a rollback, domain event handlers):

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

The test host calls `services.CompileWolverineHandlersOnStart()` (`Koto.Testing.Integration`): a Wolverine handler or
consumer that cannot be built fails at start, not on its first message.

## Gotchas

- Auth: with JWT set `options.MapInboundClaims = true` for `User.GetUserId()`. FastEndpoints endpoints are secure by default — `AllowAnonymous()` on public ones.
- A Kafka consumer lives in the infrastructure/host project; `UseKotoKafka` turns on durable local queues, so the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- A handler with nothing to `await` is not `async`: `return Task.FromResult(Decide(command));` over a synchronous `Decide`.
- Several replicas with scheduled jobs: `UseJobStore(conn)`; `JobId` is unique; `BatchJobBase<TItem>` pages by keyset (`FetchBatchAsync(after, …)`).
- Event sourcing: derive from `EventSourcedAggregateRoot<TId>` (`Koto.Domain`; it has a `Version` — declare none); the domain does not reference `Koto.EventSourcing.Marten`.
