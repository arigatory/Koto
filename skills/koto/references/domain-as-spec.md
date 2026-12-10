# The domain is the specification

In a Koto service nobody keeps a document that says what the business rules are. The domain project
says it: its folders name the concepts, its types name the rules, its tests say them as sentences.
Write domain code so that someone who knows the business — or an agent that reads only this project —
can check it without reading anything else.

The reference is `samples/Shop` in the Koto repo. Everything below is taken from it.

## Layout: one folder per aggregate

```
Shop.Domain/
  Customers/   Customer.cs  Email.cs  CustomerErrors.cs
  Orders/      Order.cs  OrderLine.cs  OrderErrors.cs  OrderEvents.cs
Shop.Application/
  Customers/   RegisterCustomer.cs  ICustomerRepository.cs
  Orders/      PlaceOrder.cs  CancelOrder.cs  GetOrder.cs  IOrderRepository.cs  OrderNotFound.cs
```

- Folders are named after the business (`Orders/`), never after the kind of class (`Entities/`, `ValueObjects/`, `Errors/`).
- The errors of an aggregate live together in `<Aggregate>Errors.cs`: the file reads as the list of its rules. Same for `<Aggregate>Events.cs`.
- A use case is one file: the command (or query), its validator if it has one, its handler.

## An aggregate

```csharp
/// <summary>What a customer asked the shop to deliver.</summary>
public sealed class Order : AggregateRoot<OrderId>
{
    /// <summary>An order holds at most this many lines.</summary>
    public const int MaxLines = 20;

    /// <summary>A customer may cancel an order this long after placing it.</summary>
    public static readonly TimeSpan CancellationWindow = TimeSpan.FromMinutes(30);

    private Order(OrderId id, CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset placedAt)
        : base(id)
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
        if (lines.Count > MaxLines) return new OrderHasTooManyLines(MaxLines);

        var order = new Order(OrderId.New(), customerId, lines, placedAt: now);
        order.AddDomainEvent(new OrderPlacedDomainEvent(order.Id, customerId));
        return order;
    }

    public Result Cancel(string reason, DateTimeOffset now)
    {
        if (IsCancelled) return new OrderAlreadyCancelled(Id);
        if (now > CancellableUntil) return new CancellationWindowClosed(CancellableUntil);

        IsCancelled = true;
        AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
        return Result.Ok;
    }

    private DateTimeOffset CancellableUntil => PlacedAt + CancellationWindow;
}
```

Write every aggregate to this recipe:

| Part | How |
|---|---|
| A rule | One line: `if (<condition in business words>) return new <ErrorNamedAfterTheRule>(<its data>);` Rules first, then a blank line, then the change of state |
| A condition that needs a name | A property or a private member that reads as a phrase: `IsCancelled`, `CancellableUntil` |
| A number a rule uses | A public constant or `static readonly` field with a `<summary>` — never a literal inside the rule |
| An operation that returns nothing | `public Result Cancel(...)`, ends with `return Result.Ok;` |
| An operation that returns something | `public Result<T> …`, ends with `return value;` |
| Creation | A private constructor and a static factory named by the business verb. `Result<Order> Place(...)`, `Result<Customer> Register(Email email)` when it can refuse; the aggregate itself when it cannot |
| Time | A `DateTimeOffset now` parameter. The model never reads the clock (`Layers.DomainShouldNotReadTheClock` checks it) |
| What happened | `AddDomainEvent(new <PastTense>DomainEvent(...))` after the state changed. An event is a fact in business words; the base record adds only an `EventId`. When the moment matters, it is a property of the event filled from `now`: `OrderCancelled(OrderId OrderId, string Reason, DateTimeOffset CancelledAt)` |
| An event nobody in the service reacts to | `[NotPublished]` on the record — otherwise the service does not start until something handles it |
| A new identity | `OrderId.New()` — `Guid.NewGuid()` lives only in the id type |
| State | `{ get; }` or `{ get; private set; }`. Nothing outside the aggregate changes it |
| EF Core | If the context needs it, add `private Order() { }` and nothing else for the database |

An event-sourced aggregate derives from `EventSourcedAggregateRoot<TId>` (also in `Koto.Domain`): rules look
the same, state changes only inside `Apply(IDomainEvent)`, and an operation ends with `RaiseEvent(new …)`.

## Errors: the rules by name

```csharp
public sealed record OrderHasNoLines()
    : Error("shop.order.no-lines", "An order needs at least one line.");

public sealed record OrderHasTooManyLines(int MaxLines)
    : Error("shop.order.too-many-lines", $"An order can hold at most {MaxLines} lines.");

public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record CancellationWindowClosed(DateTimeOffset ClosedAt)
    : Error("shop.order.cancellation-window-closed", "It is too late to cancel this order.");
```

- One record per rule, named so that `return new <Name>(…)` reads as the reason: `OrderAlreadyCancelled`, not `InvalidState`.
- Prefer a record of your own to the shared `Errors.General.*`: `OrderHasTooManyLines(MaxLines)` says more than `CollectionIsTooLarge(20, 21)`.
- The properties are what the client needs to react: the limit, the time, the id. A typed id is sent as its value.
- Code: `<context>.<entity>.<problem>`. End with `.not-found` for 404, include `.already-` for 409; anything else is 422 (400 when bound to a request field). The compiler checks the format (`KOTO003`) and warns about a "not found" spelled otherwise (`KOTO004`).
- An error only a handler can detect (`OrderNotFound`, `EmailAlreadyRegistered`) is a record in the application project. There is no shared "not found" error.

## A value object

```csharp
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    private Email(string address) => Address = address;

    public string Address { get; }

    public string Domain => Address.Split('@')[^1];

    /// <summary>The shop's own people write from the shop's domain.</summary>
    public bool BelongsToStaff => Domain == "shop.example";

    public static Result<Email> Create(string address)
    {
        if (!address.Contains('@')) return new EmailIsMalformed();

        return new Email(address.Trim().ToLowerInvariant());
    }
}
```

A `sealed record` with a private constructor and `Create`. Derive from `ValueObject` only when equality is
not "all properties are equal". Name the property after what it holds (`Address`), not `Value`.
What can be told from the value alone lives on it (`Domain`, `BelongsToStaff`), so the rule that uses it
reads as a sentence: `if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();`.

**`Create` parses; it never says "required".** It maps every string to either an `Email` or the reason it is
not one — an empty string is simply not an email (`EmailIsMalformed`). Do not write `EmailIsRequired`, and do
not return `Errors.General.ValueIsRequired` from a factory: whether an email is needed depends on who needs
it, not on what an email is. Take a non-nullable `string`.

## Where a rule lives

| The rule is about | It lives in |
|---|---|
| One value (format, length, range) | The value object's `Create` |
| Whether a value is required | Whoever needs it. An aggregate: a parameter that cannot be null (`Register(Email email)`). A request: its validator, in the open. `RuleFor(x => x.Email).MustBeValueObject(Email.Create)` — must be there (a missing one is `general.value.is-required`) and be an email. `RuleFor(x => x.Phone).MustBeValueObjectOrNull(Phone.Create)` — may be absent, but when it is there it must be a phone. A nullable type alone does not make a value optional: the name of the rule says it. In the handler: `var phone = command.Phone is null ? null : Phone.Create(command.Phone); if (phone is { IsFailure: true }) return phone.Errors;` |
| The state of one aggregate | A method of that aggregate |
| The state of two aggregates | The one that changes — see [A rule over two aggregates](#a-rule-over-two-aggregates) |
| Something only storage or another service can answer (uniqueness, existence) | The handler — as an error record of the application project |
| The shape of a request (which field is wrong) | Nowhere by hand: `MustBeValueObject(Email.Create)` binds the domain's error to the field |

A handler holds no `if` about business state, and a validator holds no business number. If a handler or
a message consumer computes something the business would call a rule, move it into the aggregate and pass
what it needs as parameters.

## A rule over two aggregates

A command changes **one** aggregate. A rule that needs a second one is written in one of three ways — pick by the
question below and do not invent a fourth (no repository inside the aggregate, no two `Add`s of changed aggregates in
one handler, no rule in the handler):

| The rule | Write |
|---|---|
| Changes A, reads B ("a banned member cannot join a meetup") | B is a **read-only argument** of A's method: `meetup.Join(member, now)`; inside, `if (member.IsBanned) return new BannedMemberCannotJoin(member.Id);`. A never calls a method of B that changes it. When A needs only one fact of B, pass the fact (`meetup.Join(member.Id, member.IsBanned, now)`) |
| Changes A from a decision that needs both A and B and belongs to neither ("the price for this customer and this order") | A **domain service**: a static class in the domain, named by the business (`Pricing`), with a pure function that takes both read-only and returns a `Result<T>`; A takes the decision: `var price = Pricing.For(customer, order); if (price.IsFailure) return price.Errors; return order.Confirm(price.Value, now);` |
| Changes A and B ("cancelling an order releases its stock") | A changes in the command and raises an event; B changes in a handler of that event (`OrderCancelledDomainEvent` → a Wolverine handler that loads the stock and calls `stock.Release(...)`). Each change commits on its own; the handler retries |

The handler loads both, calls the one method, and returns its result:

```csharp
var meetup = await meetups.GetByIdAsync(new MeetupId(command.MeetupId), ct);
if (meetup is null) return new MeetupNotFound(command.MeetupId);
var member = await members.GetByIdAsync(new MemberId(command.MemberId), ct);
if (member is null) return new MemberNotFound(command.MemberId);

return meetup.Join(member, clock.GetUtcNow());     // only the meetup changes
```

The read aggregate is not locked: only the changed one has its concurrency token checked at commit. If the rule must
also hold while B changes at the same moment, the data belongs inside one aggregate. Test the rule on the aggregate
(`meetup.Join(bannedMember, now).Should().BeFailureWith<BannedMemberCannotJoin>()`) and the order of refusals in a
`Scenario`.

## Tests: the rules as sentences

```csharp
[Fact]
public void An_order_cannot_be_cancelled_once_the_window_has_closed()
{
    var order = OrderPlacedAtNoon();

    order.Cancel("Too late", now: Noon.AddMinutes(31)).Should().BeFailureWith<CancellationWindowClosed>()
        .Which.ClosedAt.Should().Be(Noon.AddMinutes(30));

    order.IsCancelled.Should().BeFalse();
    order.Should().NotHaveRaised<OrderCancelledDomainEvent>();
}
```

- The test name is the rule in plain words, underscores for spaces. No `Method_State_Result` triples.
- Build the aggregate through its own factory and methods; a small private helper names the starting point (`OrderPlacedAtNoon()`). Take the value with `.Should().BeSuccess().Which`, not `.Value`.
- Assert the refusal by its type and its data (`BeFailureWith<T>().Which…`), what happened by the event
  (`Should().HaveRaised<T>()`), and that a refusal changed nothing (`HaveRaisedNothing()` / `NotHaveRaised<T>()`).
- `using Koto.Testing.Assertions;` gives `Should()` on results and aggregates; `using AwesomeAssertions;` gives it on
  everything else (`order.IsCancelled.Should().BeTrue()`). `.Which` after `BeFailureWith<T>()` is the error record,
  after `HaveRaised<T>()` the event.
- An event-sourced aggregate starts from `Given.History<Account>(new AccountOpened(id), new CoinsDeposited(10))`
  (`using Koto.Testing.Aggregates;`).
- A clock for tests is three lines: `sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }`.

Seven one-line tests every service has (`using Koto.Testing.Architecture;` and `using Koto.Testing.Catalog;`):

```csharp
[Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() =>
    Layers.DomainShouldBePure(typeof(Order).Assembly);

[Fact] public void The_use_cases_know_no_infrastructure() =>
    Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);

[Fact] public void Every_error_has_a_valid_and_unique_code() =>
    ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

[Fact] public void The_domain_map_is_up_to_date() =>
    DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);

[Fact] public void The_domain_takes_the_time_as_a_parameter() =>
    Layers.DomainShouldNotReadTheClock(typeof(Order).Assembly);

[Fact] public void Every_error_is_named_by_a_test() =>
    ErrorCatalog.ShouldBeCovered(typeof(ArchitectureTests).Assembly, typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

[Fact] public void Every_error_reaches_clients_in_its_fullest_form() =>
    ErrorCatalog.EnrichmentShouldBeComplete(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
```

The clock check reads the IL of the domain (lambdas and `async` methods too): `DateTime.Now`, `TimeProvider.System`,
`Guid.NewGuid()` outside an id type fail it with the method's name. `ShouldBeCovered` fails while an error of the
catalog is named by no test (`BeFailureWith<T>`, `Fails<T>`); `EnrichmentShouldBeComplete` fails while a handler can
answer an error whose fuller form exists without building it.

The map test writes `docs/domain-map.md` from the code: aggregates, operations with the errors they refuse with and
the events they raise, the numbers of the rules, errors with their HTTP status, and for every command and query the
table of its answers. The path is relative to the test file. When the file is missing or
stale the test rewrites it and fails once — run the tests again and commit the file. Read it first when
you come to an unfamiliar Koto service; after a change of behaviour read its diff (a new refusal, a new answer, a
changed status) before you commit. Never edit it by hand.

Rules that interact — the order of two refusals, a story of commands — are a `Scenario` over the real pipeline
(`using Koto.Testing.Scenarios;`, wiring in [dotnet-service.md](dotnet-service.md#tests)):

```csharp
var order = await shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));
await shop.Succeeds(new CancelOrderCommand(order, "Changed my mind"));
clock.Advance(Order.CancellationWindow + TimeSpan.FromMinutes(1));

await shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again, later"));   // not CancellationWindowClosed
```

## Specifications next to the code

A team that plans with specs (OpenSpec, a PRD, a design doc) keeps doing so — for a change that is not
built yet. Once it is built:

- the rules are in the domain and its tests; the spec of that change is archived, not maintained;
- "what does the system do" is answered by the domain map and the tests, not by a document;
- "why is it this way" is an ADR.

When a spec and the code disagree, the code is right and the spec is stale. Do not copy rule numbers or
method signatures into a document — link to the domain map.
