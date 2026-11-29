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
| `Should()` on `Result`, `Result<T>`, `AppResult`, `AppResult<T>` | `BeSuccess()`, `BeFailureWith<TError>()`, `HaveError<TError>()`, `HaveValue(x)`, `HaveErrorForField("email")`; by code: `BeFailureWith("code")`, `HaveErrors("a", "b")` |
| `Should()` on an aggregate | `HaveRaised<TEvent>()`, `NotHaveRaised<TEvent>()`, `HaveRaisedNothing()` |
| `Given.History<TAggregate>(events…)` | An event-sourced aggregate rebuilt from its past |
| `Layers` | `DomainShouldBePure`, `DomainNamespaceShouldBePure`, `ShouldNotReference` |
| `ErrorCatalog` | `ShouldBeValid(assemblies)` — every error constructs, every code is well-formed and unique; `Scan(assemblies)` lists them |
| `DomainMap` | The domain as Markdown, generated from the code and kept current by a test |
| `FakeRepository<TAgg, TId>` / `FakeIntegrationEventPublisher` | In-memory stand-ins for handler tests |

Namespaces: `Koto.Testing.Assertions`, `.Aggregates`, `.Architecture`, `.Catalog`, `.Fakes`.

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

## The domain map

<!-- snippet:koto/domain-map -->
```csharp
[Fact]
public void The_domain_map_is_up_to_date() =>
    DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);
```
<!-- /snippet -->

The test writes `docs/domain-map.md` from the code — aggregates with their operations and the numbers
their rules use, value objects, events, the error catalog, commands and queries. When the code changes,
the test rewrites the file and fails once, so the change to the map lands in the same commit.
An example: [`samples/Shop/docs/domain-map.md`](https://github.com/arigatory/Koto/blob/main/samples/Shop/docs/domain-map.md).

Summaries are quoted from XML documentation when the project generates it
(`<GenerateDocumentationFile>true</GenerateDocumentationFile>`).

## A handler with fakes

```csharp
sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository;

var orders = new FakeOrders();
orders.Add(order);

var result = await new CancelOrderHandler(orders, clock).HandleAsync(new CancelOrderCommand(order.Id.Value, "Changed my mind"));

result.Should().BeSuccess();
```

`FakeIntegrationEventPublisher` captures what was published: `publisher.GetPublishedEvent<OrderPlacedV1>()`.

## Upgrading

Within 0.5 (preview.2): `AggregateTestFixture`, `AggregateAssertions` (`ShouldHaveRaised…`) and
`IAggregateApply<TEvent>` are gone. Call the aggregate directly and assert on the result and on the
aggregate; rebuild an event-sourced aggregate with `Given.History`. Guide:
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).

## License

MIT
