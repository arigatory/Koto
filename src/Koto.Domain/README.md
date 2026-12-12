# Koto.Domain

What a domain model is built from: aggregates, value objects, typed identifiers, events, and results
instead of exceptions. No dependencies. Part of the [Koto](https://github.com/arigatory/Koto) suite.

## Install

```bash
dotnet add package Koto.Domain --prerelease
```

## What's included

| Type | Purpose |
|---|---|
| `AggregateRoot<TId>` | An aggregate that keeps its state and records the domain events it raised |
| `EventSourcedAggregateRoot<TId>` | An aggregate whose state is its events; storage lives in infrastructure (e.g. `Koto.EventSourcing.Marten`) |
| `Entity<TId>` | Equality by identifier |
| `ValueObject` | Equality by components, for value objects that need a custom one; a `record` is enough otherwise |
| `StronglyTypedId<T>` | `OrderId` instead of `Guid` |
| `Result` / `Result<T>` | The outcome of an operation: success (with a value) or every error that stopped it |
| `Error` | **Abstract** — each error is a record of its own with a stable code; its properties are its data |
| `ErrorList<TError>` | The errors of a failed result; returning it propagates all of them |
| `Errors.General` | A few shared errors: `ValueIsRequired`, `InvalidLength`, `CollectionIsTooSmall/Large`. "Not found" is typed where the entity lives: `record OrderNotFound(Guid OrderId)` |
| `IDomainEvent` / `DomainEvent` | What happened inside the service |
| `Outcome` | The base of a command's outcomes, when every ending of the command commits and the endpoint answers each ([below](#an-outcome)) |

> Repositories and the unit of work are ports of the application layer: `IRepository<TAgg, TId>` and
> `IUnitOfWork` live in **Koto.Application**. The domain knows nothing about storage.

## An aggregate

A rule is one line: a condition and the error it returns. Success is a value or `Result.Ok`.

<!-- snippet:koto/rules -->
```csharp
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
```
<!-- /snippet -->

The whole class, with its constructor and state:
[`samples/Shop/Shop.Domain/Orders/Order.cs`](https://github.com/arigatory/Koto/blob/main/samples/Shop/Shop.Domain/Orders/Order.cs).

Habits that keep it readable:

- The numbers a rule uses are named constants with a summary (`Order.MaxLines`, `Order.CancellationWindow`).
- Time comes in as a parameter (`DateTimeOffset now`); the handler gets it from `TimeProvider`. The model never asks the clock,
  and neither does `DomainEvent`: an event that needs the moment declares it (`record OrderCancelled(OrderId Id,
  DateTimeOffset CancelledAt)`, built from `now`). `EventId` is created on first read; events with the same data are equal.
- `AddDomainEvent(...)` records what happened. Events are delivered when the unit of work commits.

## Errors are types

<!-- snippet:koto/errors -->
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
<!-- /snippet -->

- `Error` is abstract: there is no `new Error(code, message)`. Define the record where the condition is
  detected — in the domain, or in the application layer when only a handler can know (`OrderNotFound`).
- A record's properties are the data it promises. They reach the client as `details`
  (`{ "orderId": "7c9e…" }` — a `StronglyTypedId` is sent as its value).
- A code is `context.entity.problem`: at least three kebab-case segments, validated when the error is created.
  The HTTP status follows from it: `*.not-found` → 404, `*.already-*` → 409.
- `Koto.Testing`'s `ErrorCatalog.ShouldBeValid(assembly)` checks every code and its uniqueness in one test.

## A value object

The only way in is a factory that can refuse, so a value of this type is always valid. The factory parses:
it turns a string into an `Email` or into the reason the string is not one. It has no "required" error —
whether an email is needed is the rule of whoever needs it (an aggregate takes an `Email` that cannot be
null; for a request field see [Koto.Validation](https://www.nuget.org/packages/Koto.Validation)).

<!-- snippet:koto/value-object -->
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
<!-- /snippet -->

## Results

```csharp
// propagate every error of a failed result
var email = Email.Create(command.Email);
if (email.IsFailure) return email.Errors;

// several factories at once — all errors are collected
var parsed = Result.Combine(Email.Create(dto.Email), Name.Create(dto.Name));
if (parsed.IsFailure) return parsed.Errors;
var (address, name) = parsed.Value;

// a collection — every bad element is reported
Result<IReadOnlyList<OrderLine>> lines = Result.Traverse(dto.Lines, line => OrderLine.Create(line.Product, line.Quantity));
```

`FirstError` is the headline of a failure — for a log line or a test. To pass a failure on, return
`Errors`: returning `FirstError` would drop the rest, and the compiler says so (`KOTO002`).

`Result<T>` also has `Map`, `Bind`, `Tap`, `Ensure`, `Match` and their async forms for those who prefer chains.

## An event-sourced aggregate

State changes only by raising events; `Apply` is the one place that mutates it.

```csharp
public sealed class Account : EventSourcedAggregateRoot<AccountId>
{
    private Account() { }

    public int Balance { get; private set; }

    public Result Withdraw(int amount)
    {
        if (amount > Balance) return new InsufficientFunds(Balance, amount);

        RaiseEvent(new CoinsWithdrawn(amount));
        return Result.Ok;
    }

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case CoinsDeposited deposited: Balance += deposited.Amount; break;
            case CoinsWithdrawn withdrawn: Balance -= withdrawn.Amount; break;
        }
    }
}
```

The base class is part of this package, so an event-sourced domain project references `Koto.Domain` only.

## An outcome

A command whose every ending must commit — a wrong password that still counts the attempt — succeeds with an outcome,
and the endpoint answers it after the commit (Koto.Api.FastEndpoints, Koto.Api.AspNetCore):

```csharp
public abstract record SignInOutcome : Outcome;
public sealed record SignedIn(TokenPair Tokens) : SignInOutcome;
public sealed record WrongPassword(int AttemptsLeft) : SignInOutcome;   // the counter is saved

public Result<SignInOutcome> SignIn(string password) => …;              // a refusal still rolls everything back
```

A refusal (`Error`) changes nothing; an outcome is a success the client may still hear as a refusal. Each concrete
outcome is `sealed` and declared next to its base: the compiler then checks that an answer names every one (`KOTO009`).

## Analyzers

The package carries compiler checks. Every project that references a Koto package gets them; there is
nothing to install.

| Rule | Reported when | Write instead |
|---|---|---|
| `KOTO001` | A result is discarded: `order.Cancel(reason, now);` on a line of its own — with or without `await` or `ConfigureAwait`, also `order?.Cancel(reason, now);` — or kept in a variable nothing reads | Return it or check it. `_ = order.Cancel(reason, now);` says it is dropped on purpose |
| `KOTO002` | `FirstError` becomes the failure: `return email.FirstError;`, `Result.Failure(email.FirstError)`, `EnrichedError.From(email.FirstError)`, the same in a `?:`, an assignment or through a variable | `return email.Errors;` |
| `KOTO003` | An error code written in the code does not match the format: `: Error("Shop.OrderNotFound", …)` would throw the moment the rule refuses. Only a constant that reaches `Error(code, …)` is a code — through the constructors of a record too; a provider's code that goes into the message is not | Three or more kebab-case segments; the message suggests one: `shop.order.not-found` |
| `KOTO004` (warning) | A code says "not found" in other words — its last segment is `missing`, `unknown`, `absent`, `does-not-exist`, `no-such`, or ends in `-not-found` — and so answers 422, not 404: `shop.order.missing`. `shop.address.missing-postcode` names what is missing and is left alone | `shop.order.not-found` |
| `KOTO005` | `.Value` of a result is read where the code has not made sure it succeeded | `if (email.IsFailure) return email.Errors;` first, or read it in the branch that knows: `email.IsSuccess ? email.Value : …` |
| `KOTO006` | A command sends a command: `dispatcher.SendAsync(…)` in a handler of a command or of a domain event, or `ICqrsDispatcher` among its dependencies, itself or through a service it takes | A domain event and its handler, a domain or application service, or the caller (endpoint, job, consumer) sends the commands one after another |
| `KOTO007` (warning) | A handler of a command or of a domain event takes `HttpClient`, `IHttpClientFactory` or a `ServiceHttpClient`: the call repeats when the command is retried and holds a pool connection while it waits | Call the service before or after the command: the caller passes its answer into the command, or a consumer of the command's integration event calls it and sends the outcome as a command |
| `KOTO008` (warning) | The same handler takes a second connection: `DbDataSource`, `DbConnection`, `IDbConnection`, `IDocumentStore`, `IDbContextFactory<T>` or a second `DbContext` type | Read through the command's own connection and transaction: a repository, the command's `DbContext` or `IDocumentSession` |
| `KOTO009` | An answer leaves an outcome out: `Answer` of `CommandEndpoint<TCommand, TOutcome, TResult>`, a lambda passed as `answer:`, or a method shaped like an answer (one parameter of an abstract outcome, an `AppResult<T>` back) does not name a concrete outcome in a type pattern — `_`, `default` and an abstract outcome between them do not count. Also a concrete outcome that is not `sealed`, or lives outside the assembly of its base | `WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),` — one arm per outcome (`AccountLocked or AccountDisabled =>` for one answer to several); `sealed record`, next to the base |
| `KOTO010` | An outcome is sent as the answer: `CommandEndpoint<TCommand, TResult>` / `MappedCommandEndpoint<TRequest, TCommand, TResult>` with an outcome for `TResult`, or `ToHttpResult(Async)` / `ToActionResult(Async)` on an outcome without `answer:` | `CommandEndpoint<TCommand, TOutcome, TResult>` and `Answer`; `.ToHttpResultAsync(http, answer: Answer)` |

All but `KOTO004`, `KOTO007` and `KOTO008` are errors, not warnings: a refusal nobody reads is a bug. A result is anything that implements
`IResultBase` — `Result`, `Result<T>`, `AppResult`, `AppResult<T>` — also inside a `Task` or a `ValueTask`.
`KOTO005` accepts a guard that leaves (`return`, `throw`, `continue`, `break`), the branch of an `if`, a `?:` or a
`switch` arm or `case`, the right side of `&&` / `||`, a check kept in a `bool`, a property pattern (`if (email is { IsFailure: true }) …`,
`if (Email.Create(text) is not { IsSuccess: true, Value: var email }) …`) and a LINQ step after
`.Where(r => r.IsSuccess)`; conditions may combine several results, and a check of `Result.Combine(a, b, …)` checks
every part; a result may be a property of a variable (`parsed.Email`) or read with `?.`. A result written over after its check is not checked. A value read straight off an expression (`(await send(…)).Value`) is told to go into a variable first. Inside an expression tree (an EF Core converter, a query) the message tells you to move the read into a method that checks the result. `KOTO008`: the command's own context is the `KotoDbContext` (or the one its repository takes); next to a repository or `IUnitOfWork` whose context lives in another project, any other `DbContext` is a second connection. `KOTO005`–`KOTO008` do not check test projects (xUnit, NUnit,
MSTest, TUnit): a test reads the value it has just arranged and builds a wrong handler on purpose. A project can lower a rule in its `.editorconfig`:
`dotnet_diagnostic.KOTO001.severity = warning`.

## Upgrading from 0.5.0-preview.9

- New: `Outcome`, the base of a command's outcomes, with the analyzer rules `KOTO009` (an answer names every outcome)
  and `KOTO010` (an outcome is not an answer).
- `DomainEvent` / `IDomainEvent` have no `OccurredAt` and read no clock: an event that needs its moment declares a
  `DateTimeOffset` property filled from `now`. `EventId` is created on first read and `init`-settable; equality ignores it.
- `Errors.General.NotFound` is removed: write a typed `XNotFound` record with a `….not-found` code.
- New analyzer rules: `KOTO003` (malformed error code, error), `KOTO004` ("not found" that answers 422, warning),
  `KOTO005` (`.Value` without a check, error); `KOTO001` / `KOTO002` catch more cases (`?.`, unread result variables,
  `ConfigureAwait`, `Result.Failure(x.FirstError)`, `?:`).
- New: `[NoHandler]` for a domain event nothing in the service reacts to; inherited, so one marked base type covers
  the events of an aggregate.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading

From 0.4: `Error` became abstract and `Result<T>.Error` became `FirstError`. Within 0.5 (preview.2):
`Result<Unit>` is `Result` and ends with `return Result.Ok;`, and `EventSourcedAggregateRoot<TId>` moved
here from `Koto.EventSourcing.Marten`. In preview.3 the [analyzers](#analyzers) start reporting discarded
results and returned `FirstError`s as errors. In preview.4 a value object's factory loses its "required"
error: it parses, and the request's validator says what must be there. The step-by-step guide with before/after code:
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).

## License

MIT
