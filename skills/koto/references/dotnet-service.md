# Building a .NET service with Koto

Exact signatures can shift between minor releases (Koto is pre-1.0; the current line is **0.5.0-preview.9**) — before writing code against a package, skim its README (`src/<Package>/README.md` in the Koto repo, or the nuget.org package page). How to write the domain itself — rules, errors, value objects, tests — is in [domain-as-spec.md](domain-as-spec.md); the error model and the migration checklists are in [error-model.md](error-model.md). The whole recipe below exists as a compiled service: `samples/Shop` in the Koto repo.

## Package selection

| Layer / need | Package |
|---|---|
| Domain model (always) | `Koto.Domain` — zero deps: `AggregateRoot<TId>`, `EventSourcedAggregateRoot<TId>`, `Entity<TId>`, `ValueObject`, `StronglyTypedId<T>`, `Result` / `Result<T>`, abstract `Error` (catalog of records), `ErrorCode`, `Errors.General`, `IDomainEvent` |
| Application layer (always) | `Koto.Application` — `ICommand`/`IQuery` + handlers, `ICqrsDispatcher`, behaviors, `AppResult` / `AppResult<T>`, `EnrichedError`, `Envelope<T>`, `IRepository`, `IUnitOfWork`, `PagedList<T>`, integration contracts |
| Request validation | `Koto.Validation` — FluentValidation v12 extensions (`MustBeValueObject`, `MustBeValueObjectOrNull`, `MustBePresent`, `ListMustContainNumberOfItems`), `ValidationBehavior`, `AddValidationBehavior()`, `AddKotoValidation(asm)` |
| State-based persistence | `Koto.Infrastructure.EFCore` — `KotoDbContext`, generic `Repository<TAgg,TId>`, `EfCoreUnitOfWork<TContext>`, strongly-typed-id conventions, `ToPagedListAsync`, Wolverine outbox wiring (`AddKotoEFCore<TContext>`) |
| Event sourcing (storage) | `Koto.EventSourcing.Marten` — implements `IEventSourcedRepository<,>` (the port is in `Koto.Application`), `MartenUnitOfWork`, projections (PostgreSQL/Marten 9). Infrastructure only: the aggregate base `EventSourcedAggregateRoot<TId>` is in `Koto.Domain` |
| HTTP API (FastEndpoints) | `Koto.Api.FastEndpoints` — `CommandEndpoint`/`QueryEndpoint`/`Mapped*`, `AddKotoApi`/`UseKotoApi`/`UseKotoFastEndpoints`, correlation, exception handler; pulls in `Koto.Api.AspNetCore` and `Koto.Validation` |
| HTTP API (Minimal API / MVC, no FastEndpoints) | `Koto.Api.AspNetCore` — `AddKotoAspNetCore`, `ToHttpResult()` / `ToActionResult()` over `AppResult<T>` → `Envelope<T>`, `KotoApiOptions`, `EnrichmentGuard` |
| Kafka messaging | `Koto.Messaging.Wolverine` — publishers/consumers, idempotency + correlation middleware |
| Durable consumer idempotency (PostgreSQL) | `Koto.Messaging.Wolverine.Postgres` — `AddPostgresProcessedMessageStore(connString)`: dedup survives restarts, auto schema, background cleanup |
| Calling other services | `Koto.Infrastructure.Http` — `ServiceHttpClient` (envelope → `Result<T>`, ACL pattern), `RemoteError`, retry/circuit-breaker, `X-Service-Key` auth |
| Logs/traces/metrics | `Koto.Observability` — `AddKotoObservability` (Serilog + OpenTelemetry) |
| Cron/batch jobs | `Koto.Scheduling` — Quartz: `ScheduledJobBase`, `BatchJobBase<TItem>` |
| Tests (domain/unit) | `Koto.Testing` — `Should()` for results and aggregates (AwesomeAssertions), `Given.History`, `Layers`, `ErrorCatalog`, `DomainMap`, `FakeRepository` |
| Tests (integration) | `Koto.Testing.Integration` — `HeaderTestAuthHandler` (+`AddHeaderTestAuthentication`/`WithTestUser`), `Eventually.AssertAsync`, `RawJsonKafkaProducer` (topic from the `Topic` const via `IntegrationEventTopics`); composes with Testcontainers/WebApplicationFactory, no container deps of its own |

## Namespaces (`using` lines agents guess wrong)

Most packages put everything in the namespace equal to the package id; the exceptions are listed in full.

| `using` | Brings |
|---|---|
| `Koto.Domain` | all of Koto.Domain: `AggregateRoot<TId>`, `EventSourcedAggregateRoot<TId>`, `Entity<TId>`, `ValueObject`, `StronglyTypedId<T>`, `Result<T>`, `Result`, `Error`, `Errors`, `ErrorList<T>`, `DomainEvent`, `IDomainEvent`, `IHasDomainEvents` |
| `Koto.Application` | all of Koto.Application: `ICommand`/`IQuery` + handlers, `ICqrsDispatcher`, `AppResult<T>`, `AppResult`, `EnrichedError`, the `ForField`/`Enrich`/`WithDetails` verbs, `Envelope<T>`, `IRepository<,>`, `IUnitOfWork`, `PagedList<T>`, `KotoApplicationOptions`, `AddKotoApplication`, integration contracts |
| `Koto.Validation` | `MustBeValueObject`, `MustBeValueObjectOrNull`, `MustBePresent`, `ListMustContainNumberOfItems`, `AddValidationBehavior`, `AddKotoValidation` |
| `Koto.Infrastructure.EFCore` | `KotoDbContext`, `Repository<TAgg,TId>`, `EfCoreUnitOfWork<TContext>`, `AddKotoEFCore`, `ToPagedListAsync` |
| `Koto.Api.FastEndpoints` | `AddKotoApi`, `UseKotoApi`, `UseKotoFastEndpoints`, `MapKotoFastEndpoints` |
| `Koto.Api.FastEndpoints.Endpoints` | **`CommandEndpoint<…>`, `QueryEndpoint<…>`, `MappedCommandEndpoint<…>`, `MappedQueryEndpoint<…>`** — every endpoint file needs this one |
| `Koto.Api.FastEndpoints.Extensions` | `User.GetUserId()` and the other `ClaimsPrincipal` helpers |
| `Koto.Api.FastEndpoints.Middleware` | `ICorrelationIdAccessor`, `CorrelationContext`, `GlobalExceptionHandler` |
| `Koto.Api.AspNetCore` | `AddKotoAspNetCore`, `ToHttpResult`/`ToActionResult`, `KotoApiOptions`, `EnrichmentGuardMode` |
| `Koto.Infrastructure.Http` | `ServiceHttpClient`, `RemoteError`, `HttpErrors`, `AddServiceHttpClient`, `AddServiceKey` |
| `Koto.Messaging.Wolverine` · `.Consuming` · `.Publishing` | `UseKotoKafka`, `KotoWolverineOptions` · `IntegrationEventConsumerBase<T>`, `IntegrationCommandConsumerBase<T>`, `IProcessedMessageStore` · the Wolverine publisher/dispatcher |
| `Koto.Messaging.Wolverine.Postgres` | `AddPostgresProcessedMessageStore` |
| `Koto.EventSourcing.Marten` · `.Projections` | `MartenEventSourcedRepository<,>`, `MartenUnitOfWork`, `AddKotoMarten` · `InlineProjection<,>`, `AsyncProjection<,>` |
| `Koto.Observability` | `AddKotoObservability` |
| `Koto.Scheduling` | `ScheduledJobBase`, `BatchJobBase<TItem>`, `AddKotoScheduling` |
| `Koto.Testing.Assertions` · `.Aggregates` · `.Architecture` · `.Catalog` · `.Fakes` | `Should()` for results and aggregates · `Given.History<T>` · `Layers` · `ErrorCatalog`, `DomainMap` · `FakeRepository<,>`, `FakeIntegrationEventPublisher` |
| `Koto.Testing.Integration` | `HeaderTestAuthHandler`, `AddHeaderTestAuthentication`, `WithTestUser`, `Eventually`, `RawJsonKafkaProducer` |

## Scaffold recipe (clean architecture, 4 projects)

There is no `dotnet new` template — scaffold by hand.

```
MyService.Domain          → Koto.Domain
MyService.Application     → Koto.Application, Koto.Validation   (+ ProjectRef: Domain)
MyService.Infrastructure  → Koto.Infrastructure.EFCore, Npgsql.EntityFrameworkCore.PostgreSQL   (+ ProjectRef: Application)
MyService.Api             → Koto.Api.FastEndpoints, FastEndpoints, Koto.Observability   (+ ProjectRef: Infrastructure)
MyService.Tests           → Koto.Testing, xunit, AwesomeAssertions   (+ ProjectRef: Application)
```

All Koto packages: `dotnet add package <Name> --prerelease` (0.5 is a preview line; keep one version across projects, e.g. `<PackageReference Include="Koto.Domain" Version="0.5.0-preview.9" />`). `net10.0`, nullable and implicit usings on.

### Domain

Folder per aggregate (`Orders/Order.cs`, `Orders/OrderErrors.cs`, `Orders/OrderEvents.cs`). The full recipe for an aggregate, its errors, a value object and their tests is in [domain-as-spec.md](domain-as-spec.md); the short form:

```csharp
public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static OrderId New() => new(Guid.NewGuid());
}

public sealed record OrderHasNoLines() : Error("shop.order.no-lines", "An order needs at least one line.");

public sealed record OrderAlreadyCancelled(OrderId OrderId) : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record OrderPlacedDomainEvent(OrderId OrderId, CustomerId CustomerId) : DomainEvent;   // base record adds EventId, OccurredAt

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

public sealed record CancelOrderCommand(Guid OrderId, string Reason) : ICommand;      // no result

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

Queries: `record GetOrderQuery(Guid OrderId) : IQuery<OrderDto>` + `IQueryHandler<GetOrderQuery, OrderDto>` with `Task<AppResult<OrderDto>> HandleAsync(...)`. `TimeProvider` is registered by `AddKotoApi()` / `AddKotoAspNetCore()`.

Repository interfaces (`IOrderRepository : IRepository<Order, OrderId>`) belong to the **Application** project. The exact contract (do not wrap in `Result<>`):

```csharp
public interface IRepository<TAgg, TId> where TAgg : AggregateRoot<TId> where TId : notnull
{
    Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default);  // null when not found
    void Add(TAgg aggregate);      // sync — actual write happens at UoW commit
    void Delete(TAgg aggregate);
}
```

A validator is keyed by the **command** type and calls the domain:

```csharp
public sealed class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerValidator() =>
        RuleFor(command => command.Email).MustBeValueObject(Email.Create);   // the error is bound to `email` by the library
}
```

### Infrastructure

```csharp
public class OrderDbContext(DbContextOptions<OrderDbContext> options) : KotoDbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
}
```

`KotoDbContext` auto-applies strongly-typed-id converters and clears domain events after save. Two ways to register:

- **With Wolverine** (events leave the service): `AddKotoEFCore<OrderDbContext>(o => o.UseNpgsql(conn))` registers the context, `IRepository<,>`, `IUnitOfWork` (`EfCoreUnitOfWork<TContext>`, TryAdd — a hand-written one wins) and the outbox; configure `builder.Host.UseWolverine(...)` as the EFCore README shows.
- **Without Wolverine, aggregates raise no domain events** (since 0.5.0-preview.8): `AddKotoEFCoreWithoutOutbox<OrderDbContext>(o => o.UseNpgsql(conn))` — registers the context, `IRepository<,>` and `EfCoreUnitOfWork<TContext>` (TryAdd). Its `CommitAsync` throws on the first raised domain event, which is the cue to add Wolverine.
- **Without Wolverine, events dispatched in-process by you**: `AddDbContext<OrderDbContext>(...)`, hand-written repositories (`Repository<TAgg,TId>` base or your own) and your own `IUnitOfWork` over the context. Do not use `EfCoreUnitOfWork<TContext>` here when aggregates raise domain events: its `CommitAsync` throws instead of dropping events when no outbox exists. `IUnitOfWork` (Koto.Application) has **three members plus a defaulted property** — implement all of them, `TransactionBehavior` calls `BeginTransactionAsync` before the handler, `CommitAsync` on a successful `AppResult`, `RollbackAsync` otherwise:

  ```csharp
  using Microsoft.EntityFrameworkCore.Storage;   // IDbContextTransaction

  public sealed class OrderUnitOfWork(OrderDbContext db) : IUnitOfWork
  {
      private IDbContextTransaction? _tx;
      public bool HasActiveTransaction => _tx is not null;

      public async Task BeginTransactionAsync(CancellationToken ct = default) =>
          _tx ??= await db.Database.BeginTransactionAsync(ct);

      public async Task CommitAsync(CancellationToken ct = default)
      {
          var events = db.ChangeTracker.Entries<IHasDomainEvents>().SelectMany(e => e.Entity.DomainEvents).ToList();
          // dispatch `events` in-process here if anything listens; KotoDbContext clears them after the save
          await db.SaveChangesAsync(ct);
          if (_tx is not null) { await _tx.CommitAsync(ct); await _tx.DisposeAsync(); _tx = null; }
      }

      public async Task RollbackAsync(CancellationToken ct = default)
      {
          if (_tx is not null) { await _tx.RollbackAsync(ct); await _tx.DisposeAsync(); _tx = null; }
      }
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

Plain `CommandEndpoint<TCommand[, TResult]>` / `QueryEndpoint<TQuery, TResult>` when the request *is* the command; route values bind into the command's properties by name (`Post("/api/meetups/{meetupId}/join")` fills `MeetupId`). Endpoints implement `Configure()` only — `HandleAsync` is sealed and dispatches through `ICqrsDispatcher`. Every response is the envelope `{ success, result, errors[], correlationId, timestamp }`: success → 200 (void commands: `result: null`), failure → status from `KotoApiOptions` (unmapped business codes **422**; customize via `AddKotoApi(o => o.Map(...))`).

### Program.cs

```csharp
builder.Services.AddKotoApi();                       // Envelope responses, status classifier, correlation, exception handler
builder.Services.AddFastEndpoints();
builder.Services.AddKotoApplication(
    o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),   // opt-in; order = execution order
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);             // scans IValidator<T> implementations
builder.Services.AddDbContext<OrderDbContext>(o => o.UseNpgsql(conn));
builder.Services.AddScoped<IOrderRepository, OrderRepository>();
builder.Services.AddScoped<IUnitOfWork, OrderUnitOfWork>();                          // or AddKotoEFCore<OrderDbContext> with Wolverine; required by AddTransactionBehavior()

var app = builder.Build();
app.UseKotoApi();                                    // correlation middleware + global exception handler
app.UseKotoFastEndpoints();                          // instead of UseFastEndpoints(): binding errors in the envelope too
```

`AddKotoApplication` validates at startup that every `ICommand`/`IQuery` in the scanned assemblies has exactly one handler and a bare result type (`o.ValidateHandlers = false` to opt out); with `AddTransactionBehavior()` the host refuses to start when no `IUnitOfWork` is registered.

### Tests

```csharp
using Koto.Testing.Assertions;      // Should() for results and aggregates
using Koto.Testing.Architecture;    // Layers
using Koto.Testing.Catalog;         // ErrorCatalog, DomainMap
using Koto.Testing.Fakes;           // FakeRepository

[Fact]
public void An_order_cannot_be_cancelled_twice()
{
    var order = Order.Place(customer, lines, Noon).Value;
    order.Cancel("Changed my mind", Noon).Should().BeSuccess();   // a result is never dropped, not even while arranging

    order.Cancel("Again", Noon).Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId.Should().Be(order.Id);
}

[Fact]
public void Cancelling_raises_OrderCancelled()
{
    var order = Order.Place(customer, lines, Noon).Value;

    order.Cancel("Changed my mind", Noon).Should().BeSuccess();

    order.Should().HaveRaised<OrderCancelledDomainEvent>().Which.Reason.Should().Be("Changed my mind");
}

// a handler with a fake repository standing in for your own interface
private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository;

[Fact]
public async Task Refuses_an_unknown_order()
{
    var result = await new CancelOrderHandler(new FakeOrders(), TimeProvider.System).HandleAsync(new CancelOrderCommand(Guid.NewGuid(), "Whatever"));

    result.Should().BeFailureWith<OrderNotFound>();
}

// the structure of the service — four one-line tests
[Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() => Layers.DomainShouldBePure(typeof(Order).Assembly);
[Fact] public void The_use_cases_know_no_infrastructure() => Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);
[Fact] public void Every_error_has_a_valid_and_unique_code() => ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void The_domain_map_is_up_to_date() => DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);
```

`FakeRepository<TAgg, TId>` has `Add`, `Delete`, `GetByIdAsync` and the property `All` (every stored aggregate); add the extra queries of your interface in the derived class. There is no `AggregateTestFixture`.

## Gotchas

- **`AddKotoEFCore<TContext>` requires Wolverine** (it wires the outbox). Without Wolverine and without domain events use `AddKotoEFCoreWithoutOutbox<TContext>`; with events but without Wolverine, plain `AddDbContext` + hand-written repositories and `IUnitOfWork` — everything else works.
- Behaviors are registered as open generics but resolved **per concrete command type**; validators as `AbstractValidator<ConcreteCommand>`.
- Auth: for `User.GetUserId()` to work with JWT, set `options.MapInboundClaims = true` in `AddJwtBearer` (maps `nameid` → `ClaimTypes.NameIdentifier`).
- FastEndpoints endpoints are secure by default — call `AllowAnonymous()` explicitly on public endpoints.
- `dotnet ef database update`: never use `--no-build` — a stale model triggers a false `PendingModelChangesWarning`.
- Wolverine discovers handlers by NAME convention: classes ending in `Handler`/`Consumer`. A class named `FooTranslator` with a valid `HandleAsync` is silently ignored — name in-process event translators `*Handler`.
- Where a Kafka consumer lives: `IntegrationEventConsumerBase<T>` is a Wolverine adapter — put it in the infrastructure/host project and call the use case from it; the use-case assembly stays free of Wolverine and passes `Layers.ShouldNotReference(…, Layers.Infrastructure)`.
- Kafka consumer group: `UseKotoKafka` **requires an explicit consumer group** (0.4.0 breaking — there is no default). Contracts are schema-transparent (raw JSON by convention, no envelope).
- Consumer retries: `UseKotoKafka` installs a default failure policy — inline retries 200ms/1s/3s, then scheduled 10s/30s/60s, then dead letter. Multi-topic races («prerequisite event not consumed yet») are routine: **throw** from the consumer to trigger a retry; a silent `return` loses data forever. Service-specific `opts.Policies.OnException<T>()` policies override the default. For dedup across restarts add `Koto.Messaging.Wolverine.Postgres` (`AddPostgresProcessedMessageStore`).
- Service-to-service auth: `X-Service-Key` header + `ServiceKey` scheme; `AddServiceHttpClient` no longer needs a hand-written `ICorrelationIdAccessor`.
- Pagination: return `PagedList<T>` via `ToPagedListAsync` — don't hand-roll skip/take. Fold `Result<T>` collections with `Result.Sequence`/`Traverse`; a result carries multiple errors, combine with `Result.Combine`, propagate with `return x.Errors;` (never `FirstError`).
- Handler results: handlers return `AppResult` / `AppResult<T>`; a domain error, `x.Errors` or a whole `Result` converts implicitly — add `ForField(...)` or `Enrich<TError>(...)` only when there is something to add. `EnrichmentGuard` (Development) throws when a fuller typed error exists but was not used.
- Typed ids at the edge: a command's properties and its result use the raw value (`Guid`); convert in the handler (`new OrderId(command.OrderId)`, `return order.Id.Value;`). A typed id as a result is serialized as `{ "value": … }`.
- A dropped result: `order.Cancel(reason, now);` on a line of its own hides a refusal and does not compile (`KOTO001`). Return the result, check `IsFailure`, assert it in a test (`.Should().BeSuccess()`), or write `_ = …` to drop it on purpose.
- A handler with nothing to `await` is not `async`; wrap the answer: `return Task.FromResult<AppResult<Guid>>(order.Id.Value);` (`Task.FromResult(AppResult.Ok)` for a command without a value).
- Http ACL: derive from `ServiceHttpClient`, register with `AddServiceHttpClient<TInterface, TImpl>(...)`; Koto envelopes are unwrapped into `Result<T>` (`ReadResultAsync<T>`) or `Result` (`ReadResultAsync`, no value) with `RemoteError`s; map non-envelope downstream errors in `MapErrorResponse` (defaults in `HttpErrors`).
- Domain events: `EfCoreUnitOfWork.CommitAsync` throws if events were raised and no outbox is registered — wire Wolverine or your own `IUnitOfWork`.
- Testing: assertions come from `Koto.Testing` with **AwesomeAssertions** (`.Should().BeSuccess()`, `.BeFailureWith<TError>()`, `.HaveErrorForField("email")`, `aggregate.Should().HaveRaised<TEvent>()`); never add FluentAssertions v8+.
- Event sourcing: the domain project derives aggregates from `EventSourcedAggregateRoot<TId>` in `Koto.Domain` and does not reference `Koto.EventSourcing.Marten`; only infrastructure does.
