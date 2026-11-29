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
| Time | A `DateTimeOffset now` parameter. The model never reads the clock |
| What happened | `AddDomainEvent(new <PastTense>DomainEvent(...))` after the state changed |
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
- Code: `<context>.<entity>.<problem>`. End with `.not-found` for 404, include `.already-` for 409; anything else is 422 (400 when bound to a request field).
- An error only a handler can detect (`OrderNotFound`, `EmailAlreadyRegistered`) is a record in the application project.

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
| Something only storage or another service can answer (uniqueness, existence) | The handler — as an error record of the application project |
| The shape of a request (which field is wrong) | Nowhere by hand: `MustBeValueObject(Email.Create)` binds the domain's error to the field |

A handler holds no `if` about business state, and a validator holds no business number. If a handler or
a message consumer computes something the business would call a rule, move it into the aggregate and pass
what it needs as parameters.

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
- Build the aggregate through its own factory and methods; a small private helper names the starting point (`OrderPlacedAtNoon()`).
- Assert the refusal by its type and its data (`BeFailureWith<T>().Which…`), what happened by the event
  (`Should().HaveRaised<T>()`), and that a refusal changed nothing (`HaveRaisedNothing()` / `NotHaveRaised<T>()`).
- `using Koto.Testing.Assertions;` gives `Should()` on results and aggregates; `using AwesomeAssertions;` gives it on
  everything else (`order.IsCancelled.Should().BeTrue()`). `.Which` after `BeFailureWith<T>()` is the error record,
  after `HaveRaised<T>()` the event.
- An event-sourced aggregate starts from `Given.History<Account>(new AccountOpened(id), new CoinsDeposited(10))`
  (`using Koto.Testing.Aggregates;`).
- A clock for tests is three lines: `sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }`.

Four one-line tests every service has (`using Koto.Testing.Architecture;` and `using Koto.Testing.Catalog;`):

```csharp
[Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() =>
    Layers.DomainShouldBePure(typeof(Order).Assembly);

[Fact] public void The_use_cases_know_no_infrastructure() =>
    Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);

[Fact] public void Every_error_has_a_valid_and_unique_code() =>
    ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

[Fact] public void The_domain_map_is_up_to_date() =>
    DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);
```

The last one writes `docs/domain-map.md` from the code: aggregates, operations, the numbers of the rules,
events, errors, commands and queries. The path is relative to the test file. When the file is missing or
stale the test rewrites it and fails once — run the tests again and commit the file. Read it first when
you come to an unfamiliar Koto service. Never edit it by hand.

## Specifications next to the code

A team that plans with specs (OpenSpec, a PRD, a design doc) keeps doing so — for a change that is not
built yet. Once it is built:

- the rules are in the domain and its tests; the spec of that change is archived, not maintained;
- "what does the system do" is answered by the domain map and the tests, not by a document;
- "why is it this way" is an ADR.

When a spec and the code disagree, the code is right and the spec is stale. Do not copy rule numbers or
method signatures into a document — link to the domain map.
