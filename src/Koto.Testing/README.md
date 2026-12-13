# Koto.Testing

Tests that read as the rules of the domain, and one-line tests that keep the structure of a service
honest. Built on AwesomeAssertions. Part of the [Koto](https://github.com/arigatory/Koto) suite.

## Install

```bash
dotnet add package Koto.Testing --prerelease
```

## What's included

| Type | Purpose |
|---|---|
| `Should()` on `Result`, `Result<T>`, `AppResult`, `AppResult<T>` | `BeSuccess()` (`.Which` is the value), `BeFailureWith<TError>()`, `HaveError<TError>()`, `HaveValue(x)`, `HaveErrorForField("email")`; by code: `BeFailureWith("code")`, `HaveErrors("a", "b")` |
| `Should()` on an aggregate | `HaveRaised<TEvent>()`, `NotHaveRaised<TEvent>()`, `HaveRaisedNothing()` |
| `Given.History<TAggregate>(events…)` | An event-sourced aggregate rebuilt from its past |
| `Layers` | `DomainShouldBePure`, `DomainNamespaceShouldBePure`, `ShouldNotReference`, `DomainShouldNotReadTheClock` |
| `ErrorCatalog` | `ShouldBeValid(assemblies)` — every error constructs, every code is well-formed and unique; `ShouldBeCovered(tests, assemblies)` — every error is named by a test; `EnrichmentShouldBeComplete(assemblies)` — no handler answers the short form of an error that has a fuller one; `Scan(assemblies)` lists them |
| `DomainMap` | The domain as a specification in Markdown: what each operation refuses with and raises, what each command answers and with which HTTP status — generated from the code and kept current by a test |
| `Scenario` | A story of commands and queries played through the real pipeline, each outcome checked on the spot |
| `InMemoryUnitOfWork` / `InMemoryRepository<TAgg, TId>` / `AddKotoInMemoryPersistence()` | In-memory storage that behaves like a database: each unit of work reads its own copy of an aggregate, writes land on commit, a commit runs the `IDomainEventHandler<T>`s of the raised events first (registered through `AddKotoInMemoryPersistence`, ADR-040), a rollback leaves nothing, and a commit over a change committed first throws `DBConcurrencyException`, and a commit that adds an id already stored throws a `DbException` with `SqlState` 23505 — like PostgreSQL, so the command is repeated and answers by its own rule, or `general.aggregate.already-exists` after the last attempt. A commit of the unit of work in the flow of a Wolverine handler outside a command throws, as on EF Core and Marten. The unit of work is also the outbox (`IIntegrationEventPublisher`): an integration event leaves with the commit into `InMemoryStore.Published`, and a refused command publishes nothing. For handler tests, scenarios and prototypes |
| `InMemoryReadModel<TKey, TModel>` | A read model in the same storage (ADR-045): a row written by a projection lands with the commit of the unit of work and is dropped by its rollback; the commit refreshes the read models the command asked for and lets one unit of work at a time refresh a key, as the database does |

Namespaces: `Koto.Testing.Assertions`, `.Aggregates`, `.Architecture`, `.Catalog`, `.Fakes`, `.Scenarios`.

## The rules as tests

A rule is named by its error type; the error's data is right there to assert.

<!-- snippet:koto/test -->
```csharp
[Fact]
public void An_order_can_be_cancelled_for_thirty_minutes()
{
    var order = OrderPlacedAtNoon();

    order.Cancel("Changed my mind", now: Noon.AddMinutes(30)).Should().BeSuccess();

    order.IsCancelled.Should().BeTrue();
    order.Should().HaveRaised<OrderCancelledDomainEvent>().Which.Reason.Should().Be("Changed my mind");
}

[Fact]
public void An_order_cannot_be_cancelled_once_the_window_has_closed()
{
    var order = OrderPlacedAtNoon();

    order.Cancel("Too late", now: Noon.AddMinutes(31)).Should().BeFailureWith<CancellationWindowClosed>()
        .Which.ClosedAt.Should().Be(Noon.AddMinutes(30));

    order.IsCancelled.Should().BeFalse();
    order.Should().NotHaveRaised<OrderCancelledDomainEvent>();
}

[Fact]
public void An_order_cannot_be_cancelled_twice()
{
    var order = OrderPlacedAtNoon();
    order.Cancel("Changed my mind", Noon).Should().BeSuccess();

    order.Cancel("Again", Noon).Should().BeFailureWith<OrderAlreadyCancelled>()
        .Which.OrderId.Should().Be(order.Id);
}
```
<!-- /snippet -->

- `BeFailureWith<TError>()` checks the first error, `HaveError<TError>()` any of them; `.Which` is the error.
  When the rule is there but not first, the failure says so and names `HaveError<TError>()`.
- `BeSuccess().Which` is the value of a `Result<T>` or `AppResult<T>`:
  `Order.Place(ann, lines, now).Should().BeSuccess().Which.Lines.Should().HaveCount(2);`
- On a handler's `AppResult` the domain error is found inside the `EnrichedError` that carries it, so the
  same assertion works one layer up: `result.Should().BeFailureWith<OrderNotFound>()`.
- `aggregate.Should()` keeps the usual object assertions (`NotBeNull`, `Be`, `BeSameAs`).
- A rejected operation should leave nothing behind: `order.Should().HaveRaisedNothing()`.

## An event-sourced aggregate

Given its history, do something, look at the outcome and at what it raised.

```csharp
var account = Given.History<Account>(new AccountOpened(id), new CoinsDeposited(10));

account.Withdraw(15).Should().BeFailureWith<InsufficientFunds>()
    .Which.Should().Be(new InsufficientFunds(Available: 10, Requested: 15));
account.Should().HaveRaisedNothing();
```

## The structure of the service

<!-- snippet:koto/architecture -->
```csharp
[Fact]
public void The_domain_depends_on_nothing_but_Koto_Domain() =>
    Layers.DomainShouldBePure(typeof(Order).Assembly);

[Fact]
public void The_use_cases_know_no_infrastructure() =>
    Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);

[Fact]
public void Every_error_has_a_valid_and_unique_code() =>
    ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
```
<!-- /snippet -->

- `Layers.DomainShouldBePure(assembly)` — the domain references only the base class library and
  `Koto.Domain`. Storage, HTTP and JSON parts of the base class library count as infrastructure. An
  exception made on purpose is named in the test: `DomainShouldBePure(assembly, "MyCompany.SharedKernel")`.
- `Layers.DomainNamespaceShouldBePure(assembly, "MyService.Domain")` — the same for a domain that shares
  its project with other layers. It reads type signatures, not method bodies; a domain in its own project
  gets the full guarantee.
- `Layers.ShouldNotReference(assembly, Layers.Infrastructure)` — no EF Core, Npgsql, Marten, Wolverine,
  Kafka, ASP.NET Core or HTTP client in the use cases. `Layers.Infrastructure` is a plain array: extend or trim it.
  The ports a handler needs — `IRepository<,>`, `IEventSourcedRepository<,>`, `IUnitOfWork` — are in
  `Koto.Application`, so a Koto service passes this check without exceptions. A Kafka consumer
  (`IntegrationEventConsumerBase<T>`) is an adapter built on Wolverine: keep it in the infrastructure or host
  project and let it call the use case, not in the use-case assembly.
- `Layers.DomainShouldNotReadTheClock(assembly)` — the domain takes the time as a parameter (`DateTimeOffset now`):
  no `DateTime.Now` / `UtcNow` / `Today`, `DateTimeOffset.Now` / `UtcNow`, `TimeProvider.System`, `Random`, and no
  `Guid.NewGuid()` outside the places where an identity is made: a strongly-typed id (`OrderId.New()`) and the
  `EventId` of a domain event. Method bodies are read — lambdas and `async` methods included — and so is the part of
  `Koto.Domain` they call. A reader kept on purpose is named by its type:
  `DomainShouldNotReadTheClock(assembly, "MyService.Domain.SystemClock")`. The test is in the next section.

## The domain map

<!-- snippet:koto/domain-map -->
```csharp
[Fact]
public void The_domain_map_is_up_to_date() =>
    DomainMap.ShouldBeUpToDate("../docs/domain-map.md",
        [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly, typeof(ApplyPromoCodeEndpoint).Assembly]);
```
<!-- /snippet -->

The test writes `docs/domain-map.md` from the code. It is a specification, not a table of contents:

- every operation of an aggregate or a value object with the errors it **refuses** with, in the order the code
  checks them, and the events it **raises**; the numbers its rules use (`CancellationWindow` = 30 minutes);
- the entities inside aggregates (`Loan` inside `Book`) with their rules and numbers (`LoanPeriod` = 14 days) —
  a number shows wherever it lives: on an aggregate, an entity, a value object or a fact;
- the domain services and facts — the other public types of the domain with rules of their own or handed to an
  operation, such as a fact from outside (`ReaderStanding(ReaderId Reader, …)`, built from its constructor) or a rule
  over two aggregates — with their conditions (`HasUnpaidFines` → `bool`) and what they refuse;
- the error catalog with the **HTTP status** each code answers by default — the same classifier the API uses
  (`ErrorHttpStatus`), so a code that should be a 404 and is not shows up as 422 right there;
- every command and query with the operations it **calls** and a table of every **answer** it can give: code,
  HTTP status, the request field it is bound to, and where it comes from (binding, the validator, the handler or
  `Order.Cancel`). A command's table starts with the fields binding requires; `ForField` binds the result it is
  called on; an answer is listed once. An error the handler enriches is shown in its fuller form;
- what a command's domain events set off in its transaction: each event's handlers (`IDomainEventHandler<T>`) in the
  order they run (by full name), the aggregates they change, the events they raise in turn and the integration events they publish. A handler's
  refusal is the command's answer, so it is in the command's table. Koto calls the handlers of an event's own
  type only, and so does the map (a handler of `DomainEvent`, an abstract event or an interface stops the start);
- the **outcomes** of a command that succeeds with an `Outcome` (`Outcomes: SignedIn, WrongPassword.`) and what its
  endpoint answers — the refusal of `CheckAsync` and of `Answer` — in its table, from `endpoint`, when the API assembly
  is passed to the map. A Minimal API or MVC `answer:` is read when it is a method or a lambda of a class.

The map does not show the conditions of a refusal (the `if` before it): a changed condition shows up in the diff of
the code, a changed number in the numbers of the rules.

All of it is read from the compiled code — validators, handlers, lambdas and `async` methods included; calls
through an interface (a repository) are not followed. When the code changes, the test rewrites the file and fails
once, so a change of behaviour shows up as a diff of the map in the same commit.
An example: [`samples/Shop/docs/domain-map.md`](https://github.com/arigatory/Koto/blob/main/samples/Shop/docs/domain-map.md).

Summaries of types, operations and constants are quoted from XML documentation when the project generates it
(`<GenerateDocumentationFile>true</GenerateDocumentationFile>`).

## The time as a parameter, every error tested, every error complete

<!-- snippet:koto/behaviour-checks -->
```csharp
[Fact]
public void The_domain_takes_the_time_as_a_parameter() =>
    Layers.DomainShouldNotReadTheClock(typeof(Order).Assembly);

[Fact]
public void Every_error_is_named_by_a_test() =>
    ErrorCatalog.ShouldBeCovered(typeof(ArchitectureTests).Assembly, typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

[Fact]
public void Every_error_reaches_clients_in_its_fullest_form() =>
    ErrorCatalog.EnrichmentShouldBeComplete(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

[Fact]
public void No_result_looks_like_the_envelope() =>
    ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(PlaceOrderHandler).Assembly);
```
<!-- /snippet -->

- `ErrorCatalog.ShouldBeCovered(tests, assemblies…)` — every error of the catalog is named by a test in the test
  assembly: `.Should().BeFailureWith<T>()`, `.Should().HaveError<T>()`, a scenario step `Fails<T>(…)`, an HTTP refusal
  `response.Should().BeRefusalWith<T>()` (Koto.Testing.Integration — for an error only an endpoint answers), or the same by
  code (`BeFailureWith("shop.order.not-found")`, `Fails(command, "…")`). Only code a test runs counts: a test method
  (xUnit, NUnit, MSTest, TUnit — not a skipped one) and what it calls in the test assembly; a helper nobody calls names
  nothing. An error no test names is a rule nobody has seen refuse. The failure lists them and the assertion to write.
- `ErrorCatalog.EnrichmentShouldBeComplete(assemblies…)` — when a record such as
  `MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeId) : EnrichedError(Cause)` exists, every handler that
  can answer `MeetupFull` must build it (`errors.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, …))`).
  The API checks the same contract at run time on one refusal; this test checks every handler at once.

## A story of several steps

Rules that are right one by one can still clash. A `Scenario` plays commands and queries through the real
pipeline — validation, behaviors, handler, each step in a scope of its own — and checks each outcome on the spot:

<!-- snippet:koto/scenario -->
```csharp
[Fact]
public async Task A_customer_registers_orders_and_changes_their_mind_in_time()
{
    var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
    await _shop.Fails<EmailAlreadyRegistered>(new RegisterCustomerCommand("Ann@Example.com"));

    var order = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 2)]));
    _clock.Advance(TimeSpan.FromMinutes(10));

    await _shop.Succeeds(new CancelOrderCommand(order, "Changed my mind"));
    await _shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again"));
}
```
<!-- /snippet -->

The clock of the story is the test's own `TimeProvider`, registered in place of `TimeProvider.System`:

<!-- snippet:koto/test-clock -->
```csharp
internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;
}
```
<!-- /snippet -->

- `Succeeds(command)` returns the value for the next steps; `Fails<TError>(command)` returns the error, so its data
  can be checked; `Fails(command, "code")` names it by code. Both look among all the errors of the step.
- When a step goes differently, the test fails with the whole story so far: every step and how it ended.
- `new Scenario(serviceProvider)` resolves `ICqrsDispatcher` per step; `new Scenario(dispatcher)` uses the one given.

## A handler over storage in memory

A handler gets a repository over an `InMemoryUnitOfWork`; the test commits like the transaction would and reads the
result back through another unit of work, as the next request would. `LockAsync` locks for real, as the database does:
until the commit or the rollback, another lock waits at most two seconds in all and then loses the race,
and a commit that changes a locked aggregate waits for it — a concurrent test on the double shows what the database
would. Only the repository's own queries are written by hand:

<!-- snippet:koto/in-memory-repository -->
```csharp
internal sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository
{
    public Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default)
    {
        var found = Where(order => cancelled is null || order.IsCancelled == cancelled).OrderByDescending(order => order.PlacedAt).ToList();
        return Task.FromResult(new PagedList<Order>([.. found.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, found.Count));
    }

    public Task<IReadOnlyList<Order>> OfCustomerAsync(CustomerId customer, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Order>>([.. Where(order => order.CustomerId == customer)]);
}
```
<!-- /snippet -->

<!-- snippet:koto/handler-test -->
```csharp
public class CancelOrderTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly InMemoryStore _store = new();

    [Fact]
    public async Task Cancels_the_order()
    {
        var order = await AnOrderPlacedAtNoon();
        var request = new InMemoryUnitOfWork(_store);

        var result = await CancelAt(Noon.AddMinutes(5), request).HandleAsync(new CancelOrderCommand(order.Value, "Changed my mind"));
        await request.CommitAsync();

        result.Should().BeSuccess();
        request.CommittedEvents.Should().ContainSingle().Which.Should().BeOfType<OrderCancelledDomainEvent>();
        (await Stored(order)).IsCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task Says_which_rule_was_broken()
    {
        var order = await AnOrderPlacedAtNoon();

        var result = await CancelAt(Noon.AddHours(1), new InMemoryUnitOfWork(_store)).HandleAsync(new CancelOrderCommand(order.Value, "Too late"));

        result.Should().BeFailureWith<CancellationWindowClosed>();
    }

    [Fact]
    public async Task Refuses_an_unknown_order()
    {
        var unknown = Guid.NewGuid();

        var result = await CancelAt(Noon, new InMemoryUnitOfWork(_store)).HandleAsync(new CancelOrderCommand(unknown, "Whatever"));

        result.Should().BeFailureWith<OrderNotFound>().Which.OrderId.Should().Be(unknown);
    }

    private static CancelOrderHandler CancelAt(DateTimeOffset now, InMemoryUnitOfWork request) =>
        new(new InMemoryOrders(request), new Clock(now));

    private async Task<OrderId> AnOrderPlacedAtNoon()
    {
        var placing = new InMemoryUnitOfWork(_store);
        var order = Order.Place(CustomerId.New(), [OrderLine.Create("Green tea", quantity: 2).Value], Noon).Value;
        new InMemoryOrders(placing).Add(order);
        await placing.CommitAsync();
        return order.Id;
    }

    private async Task<Order> Stored(OrderId id) =>
        (await new InMemoryOrders(new InMemoryUnitOfWork(_store)).GetByIdAsync(id))!;
}
```
<!-- /snippet -->

`new InMemoryUnitOfWork(store)` runs no domain event handlers: it lists the events in `CommittedEvents`. To run them
and their integration events too, register `AddKotoInMemoryPersistence()` and play the commands as a `Scenario`; what
the commits published is in `InMemoryStore.Published`.

### A read model

A read model of the service (`IReadModelProjection<TKey>`, Koto.Application) gets its table from
`InMemoryReadModel<TKey, TModel>`: `Find`, `Where`, `Save` and `Remove` over the same unit of work. A row lands with the
commit and a refused command leaves none, so a scenario reads what a client would:

<!-- snippet:koto/in-memory-read-model -->
```csharp
internal sealed class InMemoryCustomerOrders(InMemoryUnitOfWork unitOfWork)
    : InMemoryReadModel<CustomerId, CustomerOrders>(unitOfWork), ICustomerOrdersStore
{
    public Task<CustomerOrders?> FindAsync(CustomerId customer, CancellationToken ct = default) => Task.FromResult(Find(customer));

    public void Save(CustomerOrders orders) => Save(new CustomerId(orders.CustomerId), orders);
}
```
<!-- /snippet -->

<!-- snippet:koto/read-model-test -->
```csharp
[Fact]
public async Task The_orders_of_a_customer_are_kept_ready_and_follow_every_command()
{
    // The read model is refreshed in the transaction of each command, so the next query already sees it.
    var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
    (await _shop.Succeeds(new GetCustomerOrdersQuery(ann))).Should().Be(
        new CustomerOrders(ann, Placed: 0, Open: 0, Cancelled: 0, LastPlacedAt: null));

    var first = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));
    _clock.Advance(TimeSpan.FromMinutes(1));
    await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Black tea", 1)]));
    await _shop.Succeeds(new CancelOrderCommand(first, "Changed my mind"));

    (await _shop.Succeeds(new GetCustomerOrdersQuery(ann))).Should().Be(
        new CustomerOrders(ann, Placed: 2, Open: 1, Cancelled: 1, LastPlacedAt: Noon.AddMinutes(1)));
    await _shop.Fails<CustomerNotFound>(new GetCustomerOrdersQuery(Guid.NewGuid()));
}
```
<!-- /snippet -->

With `AddKotoInMemoryPersistence()` the commit runs the projections once, after the domain event handlers, and two
commands that refresh one key at the same time wait for each other (two seconds in all, then the attempt loses the
race), so `Concurrently.SendAsync` shows on the double what the database would. The domain map says which read model a
handler asks to refresh: `OrderPlacedDomainEvent` → `RefreshTheCustomersOrders`: refreshes `CustomerOrdersProjection`.

## Upgrading

From 0.5.0-preview.11 to preview.12: nothing to change. New: `InMemoryReadModel<TKey, TModel>`; the in-memory unit of
work refreshes read models inside the commit; the domain map shows the read models a handler or a command asks to
refresh (run the tests once and commit the rewritten `docs/domain-map.md` when your service has them).

From 0.5.0-preview.10 to preview.11: `LockAsync` of `InMemoryRepository` waits two seconds in all, as the database does
now; before, it waited two seconds for each aggregate.

Also from preview.9 to preview.10: `FakeRepository<TAgg, TId>` and `FakeIntegrationEventPublisher` are gone — they had no unit of
work, so a test on them never ran the domain event handlers and kept the integration events of a refused command.
Derive the repository from `InMemoryRepository<TAgg, TId>` over an `InMemoryUnitOfWork` (its own queries use
`Where`); `AddKotoInMemoryPersistence()` registers the publisher, and the published events are in
`InMemoryStore.Published`. The domain map lists the handlers of an event in the order they run and only those of its
own type, and shows the numbers of entities and facts: commit the rewritten `docs/domain-map.md`.

In the in-memory storage a commit that adds an id already stored throws a `DbException` (`SqlState` 23505), so the command
is repeated and answers by its own rule; a commit in the flow of a Wolverine handler, outside a command it sent, throws.

From 0.5.0-preview.9 to preview.10: the domain map has a new shape — operations list their refusals and events, domain
services and facts have a section, the error table has the API's HTTP status (`*.rate-limited` 429, `*.upstream-*`
503/504/502), every command and query has a table of answers that starts with its binding row. Run the tests once and
commit the rewritten `docs/domain-map.md`. `BeSuccess()` on a result with a value returns it in `.Which`.
`ShouldBeCovered` counts only code a test runs; `Scenario.Fails` looks among all the errors of a step. New:
`Layers.DomainShouldNotReadTheClock`, `ErrorCatalog.ShouldBeCovered`, `ErrorCatalog.EnrichmentShouldBeComplete`,
`Scenario`, in-memory persistence that behaves like a database (each unit of
work reads its own copy: compare data or ids across units of work, not instances). Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

Within 0.5 (preview.2): `AggregateTestFixture`, `AggregateAssertions` (`ShouldHaveRaised…`) and
`IAggregateApply<TEvent>` are gone. Call the aggregate directly and assert on the result and on the
aggregate; rebuild an event-sourced aggregate with `Given.History`. Guide:
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).

## License

MIT
