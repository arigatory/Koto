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

`KotoDbContext` applies strongly-typed-id converters, gives every aggregate a concurrency token (`xmin` on PostgreSQL; a `Version` column elsewhere — add a migration) and refuses a model where a part of an aggregate would not load with its root. Another aggregate is referenced by its id. `HasNoConcurrencyCheck()` only where the last writer should win on purpose.

Registration:

- **With Wolverine** (integration events, Kafka): `AddKotoEFCore<OrderDbContext>(o => o.UseNpgsql(conn))` — context, repositories, `IUnitOfWork`, the outbox; plus `UseKotoDurableOutbox(conn)` in `UseWolverine`.
- **Without Wolverine:** `AddKotoEFCoreWithoutOutbox<OrderDbContext>(…)`; publishing an integration event throws at commit.
- A unit of work of your own calls `DomainEventDispatcher.DispatchAsync` in its commit — recipe in the Koto.Infrastructure.EFCore README.

One database transaction holds the whole handler and its domain event handlers: raw SQL commits, rolls back and repeats with the command; a read goes through the command's own `DbContext` (`db.Database.GetDbConnection()`). Change aggregates and return: `TransactionBehavior` commits. A failed commit rolls back and forgets the attempt.

A value object read from a column: the converter is an expression tree, so it calls a method that checks the result. Tightening a value's rule makes old rows unreadable: migrate the data before you release it.

```csharp
builder.Property(c => c.Email).HasConversion(email => email.Address, value => RestoreEmail(value));

private static Email RestoreEmail(string value)   // stored valid: a value that no longer parses is broken data
{
    var email = Email.Create(value);
    return email.IsSuccess ? email.Value : throw new InvalidOperationException($"Stored email '{value}' is not valid.");
}
```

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

**Steps around the command** (every command endpoint; `HandleAsync` is sealed): `CheckAsync(command, ct)` before it — a refusal is the answer, the command is not sent (a rate limit); `AfterAsync(command, result, ct)` after the commit, before the answer, with the result, success or refusal — its exception is logged and changes nothing (a mail after the code is issued). What `CheckAsync` took and must give back if the command throws goes to `HttpContext.Response.RegisterForDispose(…)`; `AfterAsync` marks what to keep (below). A step holds one call with no consequence for the database (a counter, a limiter) — never a sequence of commands, a call that needs compensation, anything that must survive a crash ([saga](#a-call-to-another-system-whose-outcome-is-stored)).

### An ending that is saved: an outcome

A refusal rolls back, so an ending that must be saved and still refuse the client — a wrong code counted, a reused token revoking its family — is a success with an `Outcome`, and the endpoint answers it:

<!-- snippet:koto/outcomes -->
```csharp
/// <summary>How applying a promo code to an order ends. Each ending is saved.</summary>
public abstract record PromoCodeOutcome : Outcome;

public sealed record PromoCodeApplied(int DiscountPercent) : PromoCodeOutcome;

public sealed record PromoCodeUnknown(int AttemptsLeft) : PromoCodeOutcome;
```
<!-- /snippet -->

<!-- snippet:koto/outcome-endpoint -->
```csharp
public sealed class ApplyPromoCodeEndpoint(PromoCodeGuesses guesses)
    : CommandEndpoint<ApplyPromoCodeCommand, PromoCodeOutcome, DiscountDto>
{
    private PromoCodeGuesses.Guess? _guess;

    public override void Configure()
    {
        Post("/orders/{orderId}/promo-code");
        AllowAnonymous();
    }

    protected override Task<AppResult> CheckAsync(ApplyPromoCodeCommand command, CancellationToken ct)
    {
        _guess = guesses.Take(HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        if (_guess is null) return Task.FromResult<AppResult>(new TooManyPromoCodeGuesses());

        // Given back when the response is done, unless kept — also when the command throws and AfterAsync never runs.
        HttpContext.Response.RegisterForDispose(_guess);
        return Task.FromResult(AppResult.Ok);
    }

    protected override Task AfterAsync(ApplyPromoCodeCommand command, AppResult<PromoCodeOutcome> result, CancellationToken ct)
    {
        if (result.IsSuccess && result.Value is PromoCodeUnknown) _guess!.Keep();
        return Task.CompletedTask;
    }

    protected override AppResult<DiscountDto> Answer(PromoCodeOutcome outcome) => outcome switch
    {
        PromoCodeApplied applied => new DiscountDto(applied.DiscountPercent),
        PromoCodeUnknown unknown => new PromoCodeNotFound(unknown.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}
```
<!-- /snippet -->

`Answer` maps a success, a refusal of the command leaves as it is; `KOTO009` wants every concrete outcome named (`AccountLocked or AccountDisabled =>`). No body: `TResult` is `NoBody` (`OtpSent => NoBody.Value`, 204). Minimal API / MVC: `ToHttpResultAsync(http, answer: Answer)`. An error only the endpoint answers lives in the domain; its HTTP test names it: `response.Should().BeRefusalWith<PromoCodeNotFound>()`.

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

// ScannerPoller (a BackgroundService), per scan: one scope, one command, its own unit of work
await using var scope = scopes.CreateAsyncScope();
var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new ScanParcelCommand(scan.ParcelId, scan.At), stop);
```

Without the generic host: `services.AddLogging()`, `provider.ValidateKoto()` after building.

## Concurrency and repeated commands

- A lost write race (token, serialization failure, deadlock, unique violation, lock timeout) rolls the command back — tracker, outbox, queued events, raw SQL — and `TransactionBehavior` repeats it in the same scope after a random 5–25 ms × the attempt, then answers `general.aggregate.conflict` (409; a unique violation that persists: `general.aggregate.already-exists`). Nothing to catch.
- `AddTransactionBehavior(maxAttempts: 5, slowTransaction: TimeSpan.FromMilliseconds(500))` — the defaults. Do not raise attempts for aggregates other commands change at the same time: lock them ([recipe](domain-as-spec.md#a-rule-over-two-aggregates)). A command that gave up logs Warning 1104 with what helps; a slow attempt that waited for a row logs 1103.
- A hot aggregate shows in `koto.conflicts{koto.conflict.outcome=retried}` and `koto.conflict` span events; repeats and EF Core's lines about lost races are `Debug`.

## Events and messages

| Need | Write |
|---|---|
| Change another aggregate in this service | `IDomainEventHandler<TEvent>`, in the command's transaction — [recipe](domain-as-spec.md#a-rule-over-two-aggregates) |
| Tell other services about a domain event | a domain event handler that calls `publisher.PublishAsync(new OrderPlacedV1 { … OccurredAt = clock.GetUtcNow() }, ct)` — leaves with the commit, dropped by a rollback |
| A domain event nobody reacts to | `[NoHandler]` |
| Work on a Wolverine message (in-process, Kafka) | a Wolverine handler + `UseKotoInProcessMessaging(asm)` that sends a command through `ICqrsDispatcher`; it takes no storage |
| Kafka | `opts.UseKotoKafka(kafka, "orders", partitions: 12, asm).PublishIntegrationEvents(contracts)` — partitions ≥ consumer replicas; every contract has `public const string Topic`; an aggregate's event overrides `protected override string? PartitionKey => OrderId.ToString();` |
| Consume an integration event | `IntegrationEventConsumerBase<TEvent>` in the infrastructure/host project (below) |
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

Once per (consumer class, `EventId`); the mark commits with the command `ToCommandAsync` returns. A refusal is an
answer: marked, logged at `Warning` — except `general.aggregate.conflict` and what `IsTooEarly` recognises: retried, then
dead letter. The correlation travels in the `correlation-id` header (`CorrelationContext.Current`).

After a crash Wolverine (`Balanced`, the default) takes over a dead node's messages only once the node is declared stale.
One replica: `opts.Durability.Mode = DurabilityMode.Solo` takes them over at start; during a deployment with overlap two
Solo nodes run together for a while and a message may be handled twice — Koto's consumers are ready for that, a plain
Wolverine handler must be idempotent. Several replicas: lower `StaleNodeTimeout` with care — a small value ejects a node
that only paused. Measured after `kill -9` (saga probe): a consumer's message waits for the claim of the dead copy, 29 s
in Solo (5 s if the process died before the consumer took it; 64–81 s in Balanced); a message whose command had
committed is skipped without calling `ToCommandAsync`.

Marten: `AddKotoMarten(cs, opts => opts.Schema.For<Receipt>())` (every stored document type) + `UseKotoInProcessMessaging`,
**no** `UseKotoDurableOutbox`; `DaemonMode.HotCold` with several replicas. Outside `Development` it checks the schema on
start: migrate it, or `.ApplyAllDatabaseChangesOnStartup()`. The library's own tables create themselves (the user may
create tables). `AddKotoObservability()` exports spans and `koto.requests`, `koto.errors`, `koto.conflicts`,
`koto.transaction.duration`, `koto.transaction.http_calls`.

## A call to another system whose outcome is stored

A wallet hold, a booking at a partner: the call must not sit in the command, and its outcome must survive a crash (the
saga probe of 2026-12: one hold per key under every `kill -9`):

1. The command records the **intent** — the aggregate waits (`AwaitingHold`) — and its domain event handler publishes
   `HoldRequested`; both commit together. The client gets `200 {"status":"awaiting-hold","participationId":…}` at once
   and reads the outcome by that id.
2. A consumer calls the system in `ToCommandAsync`, the intent's id as the idempotency key, and returns one command:
   confirm or refuse. A client of `AddServiceHttpClient` is an ordinary constructor parameter. While the system is down,
   throw: Koto's policy retries (about 2 min), then dead-letters.
3. A confirmation is idempotent; a refusal releases whatever the key may hold; a cancellation meanwhile releases the
   hold when the confirmation comes.

```csharp
protected override async ValueTask<ICommandBase> ToCommandAsync(HoldRequested requested, CancellationToken ct)
{
    var hold = await wallet.HoldAsync(requested.ParticipationId, requested.Coins, ct);   // Idempotency-Key: the intent's id
    if (hold.IsSuccess) return new ConfirmHold(requested.MeetupId, requested.ParticipationId, hold.Value);
    if (IsRefusal(hold.Errors) || clock.GetUtcNow() - requested.OccurredAt > Deadline)
        return new RefuseHold(requested.MeetupId, requested.ParticipationId, hold.FirstError.Code);
    throw new WalletUnavailableException(requested.ParticipationId);                     // retried
}
```

- **A deadline**, closed twice: the consumer refuses once it has passed, and a scheduled job (`BatchJobBase<TItem>`)
  sends the same refusal for every intent older than it — it closes those whose message died in the dead letter queue.
  A hold that comes after the refusal is recorded and released, like after a cancellation. Another job reads
  `IMessageStore.DeadLetters` and logs an `Error` per new message type for an alert.
- **Ids from the client** (`meetupId` in the body): a retry after a lost answer gets `409 general.aggregate.already-exists`,
  not a second meetup and deposit. An operation that creates nothing (a transfer) is an aggregate itself, its id from the client.
- **Every join and confirmation changes the meetup**: 20 joins at once accepted 36 of 100 with 5 attempts (the rest 409);
  `LockAsync([meetupId])` as the first line of the join and of its confirmation made it 100 of 100 — they wait for each
  other instead of repeating.
- Not a call by the caller before the command (a crash between leaves a hold nobody knows of), not an endpoint step,
  not a Wolverine `Saga` (a second road to storage).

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

`AddServiceHttpClient<IPayments, PaymentsClient>("payments", baseUrl)`, a constructor parameter anywhere (Wolverine handlers too). A success is the result itself. Remote Koto refusals arrive as `RemoteError`s with the remote code, except answers no endpoint wrote (401, 403, unknown route, 405, 415, 5xx), mapped by status: `general.remote.upstream-unavailable` (503), `-timeout` (504), `-failed` (502, also a 400/422 without an envelope), `general.remote.rate-limited` (429); an empty success where a value is expected (`general.response.empty`) and a malformed remote code (`general.remote.unknown-error`) are 502. Timeouts are results — no `try/catch`. GET/HEAD/OPTIONS are retried; a write only with an idempotency key. Defaults: 3 s an attempt, 10 s a call.

## Tests

Domain tests and the eight one-line tests: [domain-as-spec.md](domain-as-spec.md#tests-the-rules-as-sentences). A handler over the in-memory storage:

```csharp
internal sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository
{
    // the interface's own queries read through Where(order => …)
}
```

A handler test commits like the transaction would: `new InMemoryUnitOfWork(store)` per step, then `CommitAsync()`, and
reads the result through another unit of work (`samples/Shop/Shop.Tests/CancelOrderTests.cs`). Integration events leave
with the commit into `store.Published`; a refused command publishes nothing.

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

The test host calls `services.CompileWolverineHandlersOnStart()` (`Koto.Testing.Integration`): a Wolverine handler or
consumer that cannot be built fails at start, not on its first message.

## Gotchas

- Auth: with JWT set `options.MapInboundClaims = true` for `User.GetUserId()`. FastEndpoints endpoints are secure by default — `AllowAnonymous()` on public ones.
- A Kafka consumer lives in the infrastructure/host project; `UseKotoKafka` turns on durable local queues, so the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- A handler with nothing to `await` is not `async`: `return Task.FromResult(Decide(command));` over a synchronous `Decide`.
- Several replicas with scheduled jobs: `UseJobStore(conn)`; `JobId` is unique; `BatchJobBase<TItem>` pages by keyset (`FetchBatchAsync(after, …)`).
- Event sourcing: derive from `EventSourcedAggregateRoot<TId>` (`Koto.Domain`; it has a `Version` — declare none); the domain does not reference `Koto.EventSourcing.Marten`.
