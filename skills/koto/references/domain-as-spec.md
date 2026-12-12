# The domain is the specification

The domain project says what the business rules are: folders name the concepts, types name the rules, tests say
them as sentences. Someone who knows the business — or an agent that reads only this project — can check it without
reading anything else. Everything below is taken from `samples/Shop`.

## Layout: one folder per aggregate

```
Shop.Domain/
  Customers/   Customer.cs  Email.cs  CustomerErrors.cs
  Orders/      Order.cs  OrderLine.cs  OrderErrors.cs  OrderEvents.cs
Shop.Application/
  Customers/   RegisterCustomer.cs  OpenOrders.cs  ICustomerRepository.cs
  Orders/      PlaceOrder.cs  CancelOrder.cs  FindOrders.cs  AnnounceTheCancellation.cs  IOrderRepository.cs
```

- Folders are named after the business (`Orders/`), never after the kind of class (`Entities/`, `Errors/`).
- `<Aggregate>Errors.cs` reads as the list of its rules; same for `<Aggregate>Events.cs`.
- A use case is one file: the command (or query), its validator if any, its handler; reactions to an event too.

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
| A number a rule uses | A public constant or `static readonly` field with a `<summary>` on the type that owns the rule (aggregate, entity, value object, fact) — never a literal inside the rule |
| An operation that returns nothing | `public Result Cancel(...)`, ends with `return Result.Ok;` |
| An operation that returns something | `public Result<T> …`, ends with `return value;` |
| Creation | A private constructor and a static factory named by the business verb. `Result<Order> Place(...)`, `Result<Customer> Register(Email email)` when it can refuse; the aggregate itself when it cannot |
| Time | A `DateTimeOffset now` parameter |
| What happened | `AddDomainEvent(new <PastTense>DomainEvent(...))` after the state changed: a fact in business words — ids, value objects, numbers. The base adds only `EventId`; a moment that matters is a property from `now` |
| An event nobody in the service reacts to | `[NoHandler]` — inherited: for an event-sourced aggregate mark one base type of its events |
| A part inside the aggregate | `sealed class Line : Entity<LineId>` with an `internal` constructor; changed only through the root |
| A new identity | `OrderId.New()`, a method you write in the id type (`=> new(Guid.NewGuid())`) — `Guid.NewGuid()` lives only there |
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

- One record per rule, named so that `return new <Name>(…)` reads as the reason: `OrderAlreadyCancelled`, not `InvalidState`. Prefer it to the shared `Errors.General.*`.
- The properties are what the client needs to react: the limit, the time, the id — primitives (`decimal Rubles`), since `details` is JSON.
- Code `<context>.<entity>.<problem>`: `.not-found` → 404, `.already-` → 409, otherwise 422; a field never changes it.
- An error only a handler can detect (`OrderNotFound`, `EmailAlreadyRegistered`) lives in the application project.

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

A `sealed record` with a private constructor and `Create`; `ValueObject` only when equality is not "all properties
equal". Name the property after what it holds (`Address`), not `Value`. What the value alone can tell lives on it, so
the rule reads as a sentence: `if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();`.

**`Create` parses; it never says "required".** Every string is an `Email` or the reason it is not one (`""` is
`EmailIsMalformed`). No `EmailIsRequired`, no `Errors.General.ValueIsRequired` from a factory: whether an email is
needed depends on who needs it. Take a non-nullable `string`.

## Where a rule lives

| The rule is about | It lives in |
|---|---|
| One value (format, length, range) | The value object's `Create` |
| Whether a value is required | Whoever needs it. An aggregate: a non-nullable parameter (`Register(Email email)`). A request: the type — `string Email` must be sent, `string? Phone` may be absent; the handler parses what it uses and binds the refusal to the field |
| The state of one aggregate | A method of that aggregate |
| The state of two aggregates | The one that changes — see [A rule over two aggregates](#a-rule-over-two-aggregates) |
| Something only storage or another service can answer (uniqueness, existence) | The handler — as an error record of the application project |
| The shape of a request (which field is wrong) | `.ForField(nameof(command.X))` on the parse in the handler |

A handler holds no `if` about business state, a validator no business number. Something the business would call a
rule, computed in a handler or a consumer, moves into the aggregate.

## A rule over two aggregates

A command changes **one** aggregate. A rule that needs a second one is written one of four ways — no repository inside
the aggregate, no two changed aggregates in one handler, no rule in the handler:

| The rule | Write |
|---|---|
| Changes A, reads B ("a banned member cannot join") | B is a **read-only argument**: `meetup.Join(member, now)` → `if (member.IsBanned) return new BannedMemberCannotJoin(member.Id);`. Or pass only the fact: `meetup.Join(member.Id, member.IsBanned, now)` |
| Changes A from a decision over A and B ("the price for this customer and order") | A **domain service**: a static class named by the business with a pure function → `Result<T>`; A takes the decision: `var price = Pricing.For(customer, order); if (price.IsFailure) return price.Errors; return order.Confirm(price.Value, now);` |
| Changes A and B ("an order counts against the customer's limit") | A changes in its command and raises an event; B changes in an `IDomainEventHandler<TEvent>` |
| Moves something from A to B ("send points") | A transfer aggregate, [below](#a-transfer-two-aggregates-that-change-together) |

<!-- snippet:koto/domain-event-handler -->
```csharp
public sealed class CountTheOpenOrder(ICustomerRepository customers) : IDomainEventHandler<OrderPlacedDomainEvent>
{
    public async Task<AppResult> HandleAsync(OrderPlacedDomainEvent placed, CancellationToken ct)
    {
        var customer = await customers.GetByIdAsync(placed.CustomerId, ct);
        if (customer is null) return new CustomerNotFound(placed.CustomerId.Value);

        return customer.TakeOrder();
    }
}
```
<!-- /snippet -->

The handler runs in the command's transaction, after A's changes are saved: it sees them, and its refusal refuses the
command — nothing is saved, the client gets the refusal. No compensation, no idempotency of its own; events its
aggregate raises run the next round (ten at most). Telling other services is the same kind of handler calling
`IIntegrationEventPublisher` (`Shop.Application/Orders/AnnounceTheCancellation.cs`).

The read aggregate of the first two forms is not locked; a rule that must hold while B changes at the same moment means
the data belongs in one aggregate. Test the rule on the aggregate and the order of refusals in a `Scenario`.

**The price of changing two.** The command holds both rows until it commits; commands changing the same aggregates
queue on them, every wait ends as a conflict and a repeat, opposite changes deadlock. In the review's transfer probe (40
accounts, 50 requests at once) 4–5 % of transfers gave up with 409 at the default 5 attempts (17 % at 3). Ask first:
can the invariant live in one aggregate? Can the second change come after the commit (an integration event)? If
neither, lock both before reading them, as the transfer below does: the rows are locked in the order of their ids until
the commit, so the commands wait in turn — 0 conflicts and 0 deadlocks at 50 and at 200 requests at once.

`LockAsync` runs once per command and takes one type. Two aggregates of two types (a reader and a book): lock the one
more commands change at once, in every command that changes both; the other is guarded by its version, and a lost race
repeats the command. A lock waits at most 2 s, then the attempt repeats. EF Core on PostgreSQL, Marten,
`InMemoryRepository` (it really locks).

**The second id is known only after reading the first** (the recipient is stored in the sender): read the id alone with a
query of your repository that tracks nothing, `LockAsync([from, linked])`, then load both; if the reference differs
now, `throw new DBConcurrencyException(…)` and the command repeats. If a domain event handler finds the second aggregate,
move that lookup into the command the same way, or make the second change an integration event.

### A transfer: two aggregates that change together

Points leave one account and arrive at another, in one commit. The operation is an aggregate of its own, `Transfer`; a
command changes only it, and the handlers of its domain event change the two accounts in the same transaction
(`samples/Bonus`).

**The client chooses the id.** It generates a GUID once per intention ("send 30 points to Bob"), keeps it, and sends the
same id with the same data on every retry: after a timeout, a lost answer, a restart. A new intention gets a new id.

<!-- snippet:bonus/transfer -->
```csharp
/// <summary>Points moved from one account to another. Its id comes from the client, so a repeat is recognised.</summary>
public sealed class Transfer : AggregateRoot<TransferId>
{
    private Transfer(TransferId id, AccountId from, AccountId to, int points, DateTimeOffset madeAt) : base(id)
    {
        From = from;
        To = to;
        Points = points;
        MadeAt = madeAt;
    }

    private Transfer() { }

    public AccountId From { get; private set; } = null!;
    public AccountId To { get; private set; } = null!;
    public int Points { get; private set; }
    public DateTimeOffset MadeAt { get; private set; }

    public static Result<Transfer> Make(TransferId id, AccountId from, AccountId to, Points points, DateTimeOffset now)
    {
        if (from == to) return new TransferToTheSameAccount(from);

        var transfer = new Transfer(id, from, to, points.Count, madeAt: now);
        transfer.AddDomainEvent(new TransferMadeDomainEvent(id, from, to, points, now));
        return transfer;
    }

    /// <summary>The same request again is fine: it was already done. The same id for another request is refused.</summary>
    public Result AcceptRepeat(AccountId from, AccountId to, int points)
    {
        if (From != from || To != to || Points != points) return new TransferAlreadyMadeDifferently(Id);

        return Result.Ok;
    }
}

public sealed record TransferMadeDomainEvent(TransferId TransferId, AccountId From, AccountId To, Points Points, DateTimeOffset MadeAt)
    : DomainEvent;

public sealed record TransferAlreadyMadeDifferently(TransferId TransferId)
    : Error("bonus.transfer.already-made-differently", "Another transfer has already been made under this id.");

public sealed record TransferToTheSameAccount(AccountId AccountId)
    : Error("bonus.transfer.same-account", "Points cannot move to the account they come from.");
```
<!-- /snippet -->

<!-- snippet:bonus/transfer-command -->
```csharp
public sealed record TransferPointsCommand(Guid TransferId, Guid From, Guid To, int Points) : ICommand;

public sealed class TransferPointsHandler(IAccountRepository accounts, ITransferRepository transfers, TimeProvider clock)
    : ICommandHandler<TransferPointsCommand>
{
    public async Task<AppResult> HandleAsync(TransferPointsCommand command, CancellationToken ct = default)
    {
        var (from, to) = (new AccountId(command.From), new AccountId(command.To));
        await accounts.LockAsync([from, to], ct);   // first: a copy of this command waits here, then finds the transfer

        var id = new TransferId(command.TransferId);
        if (await transfers.GetByIdAsync(id, ct) is { } earlier) return earlier.AcceptRepeat(from, to, command.Points);

        var points = Points.Create(command.Points);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.Points));

        var made = Transfer.Make(id, from, to, points.Value, clock.GetUtcNow());
        if (made.IsFailure) return made.Errors;

        transfers.Add(made.Value);
        return AppResult.Ok;
    }
}
```
<!-- /snippet -->

<!-- snippet:bonus/transfer-handlers -->
```csharp
/// <summary>The sender gives the points: refused when frozen or short of points, and so is the transfer.</summary>
public sealed class DebitTheSender(IAccountRepository accounts) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        var sender = await accounts.GetByIdAsync(made.From, ct);
        if (sender is null) return new AccountNotFound(made.From.Value);

        return sender.Send(made.Points);
    }
}

/// <summary>The recipient takes the points: refused when frozen, and so is the transfer.</summary>
public sealed class CreditTheRecipient(IAccountRepository accounts) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        var recipient = await accounts.GetByIdAsync(made.To, ct);
        if (recipient is null) return new AccountNotFound(made.To.Value);

        return recipient.Receive(made.Points);
    }
}
```
<!-- /snippet -->

**What a repeat answers.** The same id with the same sender, recipient and points: success, the same answer as the first
time, and nothing changes — even if an account has been frozen or emptied since. The same id with other data:
`bonus.transfer.already-made-differently` (409). A refused transfer is not stored, so sending it again judges it afresh.

**Why `LockAsync`, and why first.** It locks both accounts in the order of their ids until the commit, so transfers over
the same accounts wait in turn instead of conflicting or deadlocking, and a second copy of the request waits and then
reads the stored transfer. What makes a transfer happen once is its id: it is the primary key. Two commands with one id
that share no account do not wait for each other; the second insert breaks the key, the command is repeated and answers
by the stored transfer: success for the same data, `bonus.transfer.already-made-differently` for other data.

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

- The test name is the rule in plain words. Build the aggregate through its own factory and methods; a small helper
  names the starting point (`OrderPlacedAtNoon()`). The value is `.Should().BeSuccess().Which`, not `.Value`.
- Assert the refusal by type and data (`BeFailureWith<T>().Which…`), what happened by the event (`HaveRaised<T>()`),
  and that a refusal changed nothing (`HaveRaisedNothing()` / `NotHaveRaised<T>()`).
- An event-sourced aggregate starts from `Given.History<Account>(new AccountOpened(id), new CoinsDeposited(10))`.
- A test clock that a story moves on:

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

Eight one-line tests every service has (`using Koto.Testing.Architecture;`, `using Koto.Testing.Catalog;`):

```csharp
[Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() => Layers.DomainShouldBePure(typeof(Order).Assembly);
[Fact] public void The_use_cases_know_no_infrastructure() => Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);
[Fact] public void The_domain_takes_the_time_as_a_parameter() => Layers.DomainShouldNotReadTheClock(typeof(Order).Assembly);
[Fact] public void Every_error_has_a_valid_and_unique_code() => ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void Every_error_is_named_by_a_test() => ErrorCatalog.ShouldBeCovered(typeof(ArchitectureTests).Assembly, typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void Every_error_reaches_clients_in_its_fullest_form() => ErrorCatalog.EnrichmentShouldBeComplete(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
[Fact] public void No_result_looks_like_the_envelope() => ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(PlaceOrderHandler).Assembly);
[Fact] public void The_domain_map_is_up_to_date() => DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly, typeof(ApplyPromoCodeEndpoint).Assembly]);
```

The map's path is relative to the test file's folder (from `tests/MyService.Tests/`: `"../../docs/domain-map.md"`).
`ShouldBeCovered` counts an error named in a test that runs (`response.Should().BeRefusalWith<T>()` too). The map test
writes `docs/domain-map.md` from the code — operations with refusals and events, entities and facts with conditions and
numbers, errors with HTTP status, every command's answers (its endpoint's, marked `endpoint`) and the handlers its
domain events set off, in run order — and fails once when it changed: run again and commit. Read it first in an
unfamiliar service; after a change of behaviour read its diff (it shows no conditions: read those in the code diff).
Never edit it by hand.

Rules that interact — the order of two refusals, a story of commands — are a `Scenario` over the real pipeline
(`using Koto.Testing.Scenarios;`, wiring in [dotnet-service.md](dotnet-service.md#tests)); `Fails<T>` looks among all
the errors of the step:

```csharp
var order = await shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));
await shop.Succeeds(new CancelOrderCommand(order, "Changed my mind"));
clock.Advance(Order.CancellationWindow + TimeSpan.FromMinutes(1));

await shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again, later"));   // not CancellationWindowClosed
```

## Specifications next to the code

A spec describes a change not built yet; once built, the rules are the domain and its tests, "what" is the domain map,
"why" an ADR. When a spec and the code disagree, the code is right.
