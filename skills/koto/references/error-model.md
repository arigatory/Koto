# Errors, results and the envelope (Koto 0.5.0-preview.10)

One failure travels as a value from the aggregate to the client. Three layers, one shape on the wire.

| Layer | Returns | Error type | Package |
|---|---|---|---|
| Domain | `Result` / `Result<T>` | `Error` — abstract, every error is a record | Koto.Domain |
| Application (handlers, dispatcher) | `AppResult` / `AppResult<T>` | `EnrichedError` — `Inner` + `Field` + `Details` | Koto.Application |
| API (HTTP, SignalR, Kafka reply) | `Envelope<T>` | `EnvelopeError` `{ code, message, field, details }` | Koto.Application (`Envelope`), Koto.Api.* (HTTP status) |

## 1. Define errors as records

```csharp
// Domain — the rule and the data the client needs to react to it.
public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record CancellationWindowClosed(DateTimeOffset ClosedAt)
    : Error("shop.order.cancellation-window-closed", "It is too late to cancel this order.");

// Application — what only a handler can know (storage, another service).
public sealed record OrderNotFound(Guid OrderId)
    : Error("shop.order.not-found", "There is no such order.");

public sealed record EmailAlreadyRegistered(string Email)
    : Error("shop.email.already-registered", "A customer with this email address is already registered.");
```

- `Error` is abstract: `new Error("…", "…")` does not compile.
- Code = `context.entity.problem`, **at least three kebab-case segments**. A malformed literal code does not compile (`KOTO003`, the message suggests the code); a code that looks like "not found" but is not spelled `….not-found` is warning `KOTO004` (it would answer 422). `ErrorCatalog.ShouldBeValid(assemblies)` checks uniqueness, `ErrorCatalog.ShouldBeCovered(tests, assemblies)` that a test names every error.
- The record's properties are `details` on the wire, camelCase. A `StronglyTypedId` property is sent as its value: `"orderId": "7c9e…"`.
- Shared records in `Errors.General` (create with `new`): `ValueIsRequired()`, `InvalidLength(int Min, int Max)`, `CollectionIsTooSmall(int Min, int Actual)`, `CollectionIsTooLarge(int Max, int Actual)`. There is no shared "not found": write `OrderNotFound(Guid OrderId)` with a `….not-found` code. Prefer a record of your own whenever the rule has a name.
- `Message` is a default for humans and is `init`-able: `new OrderNotFound(id) { Message = "…" }`.
- No `Field` on a domain error, no `ErrorType` enum — the code carries the meaning.

## 2. Fail and succeed in the domain

```csharp
public static Result<Email> Create(string address)             // parses: is this string an email?
{
    if (!address.Contains('@')) return new EmailIsMalformed();    // "" is not an email either; there is no EmailIsRequired

    return new Email(address.Trim().ToLowerInvariant());
}

public Result Cancel(string reason, DateTimeOffset now)          // nothing to return: Result, not Result<Unit>
{
    if (IsCancelled) return new OrderAlreadyCancelled(Id);

    IsCancelled = true;
    AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
    return Result.Ok;
}
```

- Into `Result<T>` convert implicitly: a `T`, an error record, `other.Errors`. Into `Result`: an error record, `other.Errors`; success is `Result.Ok`.
- `Result.Combine(Email.Create(a), Name.Create(b))` collects **all** errors and gives a tuple of values. Collections: `Result.Traverse(items, Item.Create)`, `Result.Sequence(results)`, `Result.TraverseAsync(items, CreateAsync, FailureMode.FailFast, ct)`.
- `result.Errors` is every error; `result.FirstError` is the headline for a log or a test. To pass a failure on: `return result.Errors;`.
- `result.Value` only after `if (result.IsFailure) return result.Errors;` — reading it unchecked does not compile (`KOTO005`; tests are exempt, write `.Should().BeSuccess().Which` there).
- There is no `Unit` (`Result<Unit>`, `Unit.Value` and `AppResult<Unit>` do not compile) and no `Success()` without a value: it is `Result.Ok` / `AppResult.Ok`.

## 3. Leave the handler

A domain outcome is the handler's answer as it is — an error record, `x.Errors`, a whole `Result`:

```csharp
public sealed class CancelOrderHandler(IOrderRepository orders, TimeProvider clock)
    : ICommandHandler<CancelOrderCommand>
{
    public async Task<AppResult> HandleAsync(CancelOrderCommand command, CancellationToken ct = default)
    {
        var order = await orders.GetByIdAsync(new OrderId(command.OrderId), ct);
        if (order is null) return new OrderNotFound(command.OrderId);

        return order.Cancel(command.Reason, clock.GetUtcNow());
    }
}

public sealed class PlaceOrderHandler(ICustomerRepository customers, IOrderRepository orders, TimeProvider clock)
    : ICommandHandler<PlaceOrderCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand command, CancellationToken ct = default)
    {
        var customer = await customers.GetByIdAsync(new CustomerId(command.CustomerId), ct);
        if (customer is null) return new CustomerNotFound(command.CustomerId);

        var lines = Result.Traverse(command.Lines, line => OrderLine.Create(line.Product, line.Quantity));
        if (lines.IsFailure) return lines.Errors.ForField(nameof(command.Lines));

        var placed = Order.Place(customer.Id, lines.Value, clock.GetUtcNow());
        if (placed.IsFailure) return placed.Errors;

        var order = placed.Value;
        orders.Add(order);
        return order.Id.Value;
    }
}
```

Add to an error only when the handler knows something the domain does not:

| Verb | On | Use when |
|---|---|---|
| `.ForField(nameof(command.Email))` | an error record; `x.Errors`; a `Result` / `Result<T>` | The handler knows which request field caused it. The API camelCases the name |
| `.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alt.Id))` | `x.Errors` | A fuller error with data only the application has; the other errors pass through as they are |
| `.WithDetails(("key", value))` | an error record | An optional extra; the record's properties stay the contract |

- Nothing to add → no verb: `return x.Errors;`. There is no `.Enrich()` without arguments.
- The lambda of `Enrich<TError>` is synchronous: load what the fuller error needs before the call. `x.Errors` is a list (empty on success), so `x.Errors.Any(e => e is MeetupFull)` tells whether the lookup is needed at all.
- A fuller error is a record deriving from `EnrichedError` that wraps its cause: `record MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeMeetupId) : EnrichedError(Cause)`. Give it no other `Error`-typed parameters. Once it exists, every `MeetupFull` must leave through it: the one-line test `ErrorCatalog.EnrichmentShouldBeComplete(assemblies)` reads every handler and fails when one can answer a bare `MeetupFull`; at run time `EnrichmentGuard` (Koto.Api.AspNetCore) throws in Development when one reaches the response.
- Success: `return dto;` (`AppResult<T>`), `return AppResult.Ok;` (`AppResult`).
- `AppResult` is the final answer: `IsSuccess` / `IsFailure`, `Value`, `Errors`, `FirstError`, `Map`, `Match`, `MatchAsync`. No `Bind` / `Tap` / `Ensure` — build chains on the domain `Result<T>`.
- `return x.FirstError;`, `Result.Failure(x.FirstError)` or `x.IsFailure ? x.FirstError : …` drop the other errors and do not compile (`KOTO002`): `return x.Errors;`.
- A command may run more than once: after a write conflict `TransactionBehavior` repeats it, then answers `general.aggregate.conflict` (409). The handler does not catch anything for it.

## 4. Validation (Koto.Validation)

```csharp
public sealed class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerValidator() =>
        RuleFor(command => command.Email).MustBeValueObject(Email.Create);   // the rule lives once, in the domain
}
```

Before validation, binding is strict: a non-nullable property missing from the body or sent as `null` is a 400 `general.value.is-required` with its `field` — the type of the command is its rule of presence. `ValidationBehavior` (placed by `AddValidationBehavior()`) then stops before the handler with one error per failure, bound to its field: a value the factory refuses keeps the domain record (`shop.email.malformed`) with its properties as `details`; a value the validator requires and the request left out is `general.value.is-required` (the factory is not asked); a plain FluentValidation rule becomes `validation.<rule>.failed` (`validation.not-empty.failed`, `validation.maximum-length.failed`, `validation.predicate.failed` for `Must`) with `details.rule`, and `.WithErrorCode("shop.order.too-big")` keeps a full Koto code. `MustBeValueObjectOrNull(Phone.Create)` is the rule for a value that may be absent; `MustBePresent()` for one the type cannot express. A validator for anything other than a command or query stops the start.

## 5. On the wire: `Envelope<T>`

```json
HTTP 200  { "success": true,  "result": "7c9e…", "errors": [],
            "correlationId": "0f3c…", "timestamp": "2026-11-29T12:05:00Z" }

HTTP 409  { "success": false, "result": null,
            "errors": [ { "code": "shop.order.already-cancelled", "message": "The order is already cancelled.",
                          "field": null, "details": { "orderId": "7c9e…" } } ],
            "correlationId": "0f3c…", "timestamp": "2026-11-29T12:05:09Z" }
```

- Success is wrapped too; a command without a value answers 200 with `result: null`. Failures are `Envelope<object?>`.
- `details` = the record properties of the whole chain (cause → fuller error → `WithDetails`). `field` is camelCased per path segment.
- The result type is what goes to the wire: return `Guid`, a DTO record, `PagedList<T>` — not a typed id or an aggregate.
- FastEndpoints: the base endpoints declare `Envelope<TResult>`; `UseKotoFastEndpoints()` renders binding failures in the same envelope.
- Minimal API / MVC: `dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(httpContext)` / `.ToActionResultAsync(this)`. Only application results are accepted.
- Other transports: `appResult.ToEnvelope(timeProvider.GetUtcNow(), correlationId)`.

### HTTP status — a coarse class, chosen by `KotoApiOptions`

| Rule (first match; with several errors the first error decides) | Status |
|---|---|
| `Map("payments.gateway.failed", 502)` — exact code | as configured |
| `Map(e => e.Code.StartsWith("billing.", StringComparison.Ordinal) ? 402 : null)` — custom rule | as configured |
| code ends with `.not-found` | 404 |
| code contains `.already-` or ends with `.conflict` (`general.aggregate.conflict` after the command repeats ran out) | 409 |
| code ends with `.unauthorized` / `.forbidden` | 401 / 403 |
| code ends with `.rate-limited` / `.upstream-unavailable` / `.upstream-timeout` / `.upstream-failed` | 429 / 503 / 504 / 502 |
| code starts with `general.` or `validation.`, or the error is bound to a `field` | 400 |
| anything else — a business rule said no | 422 (`FallbackStatusCode`) |
| an exception mapped with `Map<TException>(e => error)` | the status of that error's code |
| a request aborted by the client | 499, no body |
| any other exception (`UseKotoApi` / `UseKotoExceptionHandler`) | 500 |

The match is on the text of the code: `shop.order.not-found` is 404, `shop.order.missing` is 422 (warning `KOTO004`), `shop.order-not-found` does not compile (`KOTO003`). Configure with `AddKotoApi(o => o.Map(...))` or `AddKotoAspNetCore(o => o.Map(...))`. Map an exception only when a client can act on it; exceptions stay for the unexpected.

## 6. Clients

- Branch on `success`. On failure walk `errors[]`: switch on `code` for behaviour, read `details` for data, show `message` at the input named by `field`, show the rest globally.
- 4xx/5xx bodies are the same envelope.
- Another Koto service: `ServiceHttpClient.ReadResultAsync<T>(Http.GetAsync(…, ct), ct)` → `Result<T>`, `ReadResultAsync(Http.PostAsync(…, ct), ct)` → `Result` — pass the call, so a timeout, an open circuit or a refused connection is a failed result too. Failures are `RemoteError` records (the remote code) or `HttpErrors` (`general.remote.upstream-unavailable` / `-timeout` / `-failed`, `general.remote.rate-limited`); return them from the handler like any other result. Non-Koto responses map through `MapErrorResponse`.

## 7. Tests

```csharp
Email.Create("ann.example.com").Should().BeFailureWith<EmailIsMalformed>();

order.Cancel("Again", now).Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId.Should().Be(order.Id);
order.Should().HaveRaised<OrderCancelledDomainEvent>().Which.Reason.Should().Be("Changed my mind");

var result = await handler.HandleAsync(new CancelOrderCommand(unknown, "Whatever"));
result.Should().BeFailureWith<OrderNotFound>().Which.OrderId.Should().Be(unknown);   // .Which is the OrderNotFound, looked up inside the EnrichedError
appResult.Should().HaveErrorForField("email");   // case-insensitive: the handler wrote nameof(command.Email), the wire says "email"
```

`using Koto.Testing.Assertions;` (plus `using AwesomeAssertions;` for plain values). Also `BeSuccess()` (`.Which` is the value), `HaveValue(x)`, `HaveError<TError>()` (any error, not only the first), and by code where the code itself is the contract: `BeFailureWith("shop.email.malformed")`, `HaveErrors("a", "b")`. Built on AwesomeAssertions — never add FluentAssertions v8+. `ErrorCatalog.ShouldBeCovered` fails while an error of the catalog is named by no test.

## Migration

Full guide with before/after code: `docs/migrations/0.4-to-0.5.md` in the Koto repo. Bump every Koto package at once, build, start the service once, and work through what the compiler and the start-up checks say — most steps below announce themselves that way.

### From 0.5.0-preview.9 to preview.10

1. Domain events have no `OccurredAt`: an event that needs its moment gets a `DateTimeOffset` property from `now`. Integration events: `new X(…) { OccurredAt = clock.GetUtcNow() }` (required); an event of an aggregate overrides `protected override string? PartitionKey => Id.ToString();`.
2. `Errors.General.NotFound` is gone → a typed `XNotFound` record (`….not-found`). Fix what KOTO001–005 report (`?.`, unread result variables, `Result.Failure(x.FirstError)`, malformed codes, unchecked `.Value`).
3. `AddValidationBehavior()` written where validation runs (`AddKotoValidation` only registers validators). Clients match `validation.<rule>.failed`, not `validation.rule.failed`. Validators keep no state (singletons).
4. Optional request fields become nullable (strict binding answers 400 `general.value.is-required`). `GlobalExceptionHandler` → `UseKotoExceptionHandler()` / `UseKotoApi()`; known exceptions → `Map<TException>(e => error)`.
5. `AddTransactionBehavior()` wherever an `IUnitOfWork` is registered (or `WithoutTransactions()`); outside the generic host `services.AddLogging()` and `provider.ValidateKoto()`. Remove `try/catch` of concurrency exceptions around `SendAsync`: a conflict is `general.aggregate.conflict`.
6. EF Core: a `Version` migration on non-PostgreSQL providers; `AutoInclude`/owned parts; `Repository<,>(RepositoryContext)`; no `SaveChangesAsync` in handlers; a hand-written unit of work calls `ClearDomainEvents()` before it saves.
7. Events: delete `PublishDomainEventsFromEntityFrameworkCore`; `[NotPublished]` on events nobody handles; translations → `DomainEventTranslator<,>`; `IIntegrationEventPublisher` sends with the commit (a Wolverine handler without a unit of work returns the event as a cascading message).
8. Marten: `AddKotoMarten` + `UseKotoInProcessMessaging` (no `UseKotoDurableOutbox`), or `AddKotoMartenWithoutOutbox`; an aggregate's own `Version` member is renamed.
9. Messaging: `UseKotoKafka(kafka, group, partitions: n, asm)`; `AddPostgresProcessedMessageStore` in production (the idempotency table is recreated on first use); consumers' `HandleAsync(event, envelope, ct)`; `CorrelationContext` from `Koto.Application`; `AddKotoObservability()` without a provider.
10. HTTP clients: `ReadResultAsync<T>(Http.GetAsync(…, ct), ct)`; `HttpErrors.ServerUnexpected` / `HttpFailure` → `UpstreamUnavailable` / `UpstreamTimeout` / `UpstreamFailed` / `RateLimited`; writes that may repeat carry `WithIdempotencyKey(<operation id>)`.
11. Scheduling: `BatchJobBase.FetchBatchAsync(TItem? after, …)`; old Quartz job keys deleted once.
12. Tests: add `DomainShouldNotReadTheClock`, `ShouldBeCovered`, `EnrichmentShouldBeComplete`; commit the rewritten domain map.

### From 0.5.0-preview.4 to preview.9

1. A required value that is not a value object (a list of lines): `RuleFor(x => x.Lines).MustBePresent()` — a missing one is `general.value.is-required`. `ListMustContainNumberOfItems` no longer throws on `null` (preview.5).
2. A service that references WolverineFx itself moves to 6.x; Koto brings `WolverineFx.RuntimeCompilation`. `WolverineOptionsExtensions.ContractJson` is a method (preview.6).
3. `IEventSourcedRepository<,>` is in `Koto.Application`: `using Koto.Application;`, and the application project drops `Koto.EventSourcing.Marten` (preview.7).
4. Nothing to change for preview.8: `AddKotoEFCoreWithoutOutbox<TContext>` (EF Core without Wolverine) and route-only FastEndpoints commands without a body are additions.
5. preview.9: a Wolverine handler in a Marten service may take `IEventSourcedRepository<,>` and `IUnitOfWork`; delete a hand-written `AlwaysUseServiceLocationFor<IDocumentSession>()`.

### From 0.5.0-preview.3 to preview.4

1. A value object's factory parses and has no "required" error: `Create(string? value)` that starts with `return new EmailIsRequired();` (or `Errors.General.ValueIsRequired`) → `Create(string value)` with the rules about the value only; delete the record. An empty string is refused by the next rule (`EmailIsMalformed`).
2. `MustBeValueObject` reports a missing value (`null`) as `general.value.is-required`, bound to the field, without calling the factory. Clients that matched the value object's own "required" code switch to `general.value.is-required`.
3. A value that may be absent: `RuleFor(x => x.Phone).MustBeValueObjectOrNull(Phone.Create)` (`.When(x => x.Phone is not null)` still works). `RuleFor(x => x.Phone!)` no longer needs the `!`.

### From 0.5.0-preview.2 to preview.3

Nothing is removed; two analyzers arrive with the packages and report existing code as errors.

1. `KOTO001` — a result is discarded (`order.Cancel(reason, now);`, `await dispatcher.SendAsync(command, ct);` on a line of its own) → return it or check `IsFailure`; in a test assert it (`.Should().BeSuccess()`); `_ = …` when it is dropped on purpose.
2. `KOTO002` — `return x.FirstError;` / `return x.FirstError.ForField("email");` → `return x.Errors;` / `return x.Errors.ForField("email");`.
3. In tests `((Action)(() => Email.Create(null!))).Should().Throw<…>()` drops a result → `Func<object>`. A call verified on an NSubstitute mock (`await mock.Received(1).SendAsync(…)`) is not reported.

### From 0.5.0-preview.1 to preview.2

1. `Result<Unit>` → `Result`; `AppResult<Unit>` → `AppResult`; `return Unit.Value;` → `return Result.Ok;` (domain) or `return AppResult.Ok;` (handler). `Result.Success()` → `Result.Ok`, `AppResult.Success()` → `AppResult.Ok`. `Unit` is removed.
2. `ICommandHandler<TCommand>.HandleAsync` returns `Task<AppResult>`.
3. `return x.Errors.Enrich();` → `return x.Errors;`; `return new SomeError(...).Enrich();` → `return new SomeError(...);`. `x.Errors.Enrich(e => e is X x ? new Fuller(x, …) : e.Enrich())` → `x.Errors.Enrich<X>(x => new Fuller(x, …))`. `new EnrichedError(e) { Field = "f" }` → `e.ForField("f")`; a bare `new EnrichedError(e)` → `EnrichedError.From(e)`. `ForField(...)` is unchanged.
4. Event-sourced aggregates: `using Koto.Domain;` instead of `using Koto.EventSourcing.Marten;`; remove the `Koto.EventSourcing.Marten` reference from the domain project. Since preview.7 `IEventSourcedRepository<,>` is in `Koto.Application` too: the application project drops that reference as well.
5. Tests: `AggregateTestFixture` / `ShouldHaveRaisedEvent` / `IAggregateApply` are gone → call the aggregate, then `result.Should().BeFailureWith<TError>()` and `aggregate.Should().HaveRaised<TEvent>()`; `Given.History<T>(events)` for an event-sourced aggregate.
6. `ServiceHttpClient.ReadResultAsync<Unit>` → `ReadResultAsync` (returns `Result`).
7. A command declared as `ICommand<Result<T>>` or without a registered `IUnitOfWork` under `AddTransactionBehavior()` now stops the application at start.

### From 0.4 to 0.5

1. `new Error("code", "msg")` → one `sealed record` per error; `Errors.General.X(...)` → `new Errors.General.X(...)`; codes to ≥3 segments. Add the `ErrorCatalog.ShouldBeValid` test.
2. `result.Error` → `result.FirstError` (display only); `return x.Error;` → `return x.Errors;`. `TapError` → `TapErrors`; `Match` receives the whole error list.
3. Handlers: `Task<Result<T>>` → `Task<AppResult<T>>`, `Task<Result<Unit>>` → `Task<AppResult>`; `Error.Field` → `.ForField(...)`; `ICqrsDispatcher` returns `AppResult`.
4. `AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm)` + `AddKotoValidation(asm)`; replace `MustBeEntity` / `NotEmptyWithKotoError` / `LengthWithKotoError` with `MustBeValueObject` or plain rules.
5. `app.UseFastEndpoints()` → `app.UseKotoFastEndpoints()`; drop `AddProblemDetails`; `KotoHttpErrorOptions` → `KotoApiOptions`; `SendCommandAsync` / `SendQueryAsync` are gone — endpoints implement `Configure()` only.
6. Clients: read `success` and `errors[].code/message/field/details`; `errorCode`, `title`, `detail`, `status` no longer exist; a command without a value returns 200 + `result: null` instead of 204.
7. EF Core: an outbox (Wolverine) or a custom `IUnitOfWork` is required where aggregates raise events. `Specification*` types are removed.
8. Marten consumers: Marten 8 → 9 — re-check projections.
