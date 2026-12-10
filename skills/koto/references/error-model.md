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

- `Error` is abstract; code `context.entity.problem`, ≥3 kebab-case segments (`KOTO003`/`KOTO004` check it; `ErrorCatalog.ShouldBeValid` — uniqueness).
- The record's properties are `details` on the wire, camelCase; a `StronglyTypedId` is sent as its value.
- `Errors.General` (create with `new`): `ValueIsRequired()`, `InvalidLength(Min, Max)`, `CollectionIsTooSmall(Min, Actual)`, `CollectionIsTooLarge(Max, Actual)`. No shared "not found"; prefer a record of your own whenever the rule has a name.
- `Message` is `init`-able: `new OrderNotFound(id) { Message = "…" }`. No `Field` on a domain error, no `ErrorType` enum.

## 2. Results in the domain

- Into `Result<T>` convert implicitly: a `T`, an error record, `other.Errors`. Into `Result`: an error record, `other.Errors`; success is `Result.Ok`. No `Unit`, no `Success()`.
- `Result.Combine(Email.Create(a), Name.Create(b))` collects **all** errors and gives a tuple. Collections: `Result.Traverse(items, Item.Create)`, `Result.Sequence(results)`, `Result.TraverseAsync(items, CreateAsync, FailureMode.FailFast, ct)`.
- `result.Errors` is every error, `FirstError` a headline for logs. `.Value` after any check the compiler can follow (`KOTO005`); a value read off an expression (`(await Send(…)).Value`) goes into a variable first.

## 3. Leave the handler

A domain outcome is the handler's answer as it is — an error record, `x.Errors`, a whole `Result` (examples: [SKILL.md](../SKILL.md), [dotnet-service.md](dotnet-service.md#application)).

Add to an error only when the handler knows something the domain does not:

| Verb | On | Use when |
|---|---|---|
| `.ForField(nameof(command.Email))` | an error record; `x.Errors`; a `Result` / `Result<T>` | The handler knows which request field caused it. The API camelCases the name |
| `.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alt.Id))` | `x.Errors` | A fuller error with data only the application has; the other errors pass through as they are |
| `.WithDetails(("key", value))` | an error record | An optional extra; the record's properties stay the contract |

- Nothing to add → no verb: `return x.Errors;`.
- `Enrich<TError>`'s lambda is synchronous: load first; `x.Errors.Any(e => e is MeetupFull)` tells whether to load.
- A fuller error wraps its cause: `record MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeMeetupId) : EnrichedError(Cause)`. Once it exists every `MeetupFull` must leave through it (`ErrorCatalog.EnrichmentShouldBeComplete`; `EnrichmentGuard` in Development).
- Success: `return dto;` / `return AppResult.Ok;`. `AppResult` has `Map`, `Match`, `MatchAsync` — no `Bind` / `Tap`; chain on `Result<T>`.

## 4. Validation (Koto.Validation)

Binding comes first: `T` must be sent, `T?` may be absent, an unreadable body is `general.request.malformed`. The handler parses the values it needs (`if (email.IsFailure) return email.Errors.ForField(nameof(command.Email));`). A validator covers what only the request needs, and `ValidationBehavior` answers one error per failure, bound to its field:

| Rule | Answer |
|---|---|
| `MustBePresent()` (what the type cannot make required) | `general.value.is-required` when missing |
| `MustBeValueObjectOrNull(Phone.Create)` | absent is fine; a present value keeps the factory's record (`shop.phone.malformed`) |
| `MustBeValueObject(Email.Create)` | required and parsed — only when the handler does not parse it itself |
| plain FluentValidation | `validation.<rule>.failed` (`validation.not-empty.failed`) with `details.rule` |
| `Must(…)` / `MustAsync(…)` | always `.WithErrorCode("shop.order.too-big")` — a full code is kept |

## 5. On the wire: `Envelope<T>`

```json
HTTP 200  { "success": true,  "result": "7c9e…", "errors": [],
            "correlationId": "0f3c…", "timestamp": "2026-11-29T12:05:00Z" }

HTTP 409  { "success": false, "result": null,
            "errors": [ { "code": "shop.order.already-cancelled", "message": "The order is already cancelled.",
                          "field": null, "details": { "orderId": "7c9e…" } } ],
            "correlationId": "0f3c…", "timestamp": "2026-11-29T12:05:09Z" }
```

- Success is wrapped too; a command without a value answers 200 with `result: null`. `details` is the record properties of the whole chain; `field` is camelCased.
- Return `Guid`, a DTO record, `PagedList<T>` — not a typed id or an aggregate.
- Minimal API / MVC: `dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(httpContext)` / `.ToActionResultAsync(this)`. Other transports: `appResult.ToEnvelope(timeProvider.GetUtcNow(), correlationId)`.

### HTTP status — a coarse class (`ErrorHttpStatus`, the same for the API and the domain map)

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

Configure with `AddKotoApi(o => o.Map(...))` / `AddKotoAspNetCore(o => o.Map(...))`. Map an exception only when a client can act on it.

## 6. Clients

- Branch on `success`; on failure switch on `errors[].code`, read `details`, show `message` at the input named by `field`, the rest globally. 4xx/5xx bodies are the same envelope.
- Another Koto service: `ServiceHttpClient.ReadResultAsync<T>(Http.GetAsync(…, ct), ct)` → `Result<T>` ([dotnet-service.md](dotnet-service.md#calling-another-service)).

## 7. Tests

```csharp
order.Cancel("Again", now).Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId.Should().Be(order.Id);
result.Should().BeFailureWith<OrderNotFound>().Which.OrderId.Should().Be(unknown);   // looked up inside the EnrichedError
appResult.Should().HaveErrorForField("email");                                      // case-insensitive
```

Also `BeSuccess()` (`.Which` is the value), `HaveValue(x)`, `HaveError<TError>()` (any position), by code `BeFailureWith("shop.email.malformed")`, `HaveErrors("a", "b")`.

## Migration

Guide with before/after code: `docs/migrations/0.4-to-0.5.md`. Bump every Koto package at once, build, start once, run the tests, and do what the compiler, the start-up checks and the one-line tests say. What they do **not** say:

### From 0.5.0-preview.9 to preview.10

1. Domain events have no `OccurredAt` (a moment is a property from `now`); integration events need `{ OccurredAt = clock.GetUtcNow() }` and have no `CorrelationId` (header only).
2. Strict binding: a non-nullable request property missing or `null` is 400 `general.value.is-required`; make optional ones `T?`. An unreadable body is `general.request.malformed`. Plain FluentValidation rules answer `validation.<rule>.failed`.
3. A write conflict is a result: the command repeats in its own scope inside one transaction, then answers 409 `general.aggregate.conflict`. Remove `try/catch` of concurrency exceptions; make external writes idempotent.
4. EF Core: a `Version` migration on non-PostgreSQL providers. Raw SQL in a handler is part of the command.
5. `IIntegrationEventPublisher` sends with the commit. A domain event changing another aggregate → `DomainEventHandler<TEvent>`.
6. Idempotency: the Postgres table is `koto.consumed_messages`; preview.9's `processed_messages` stays for old replicas — drop it after the rollout. Deploy when consumers have caught up.
7. HTTP clients: POST/PUT/PATCH/DELETE are retried only with `WithIdempotencyKey`; remote failures are 502/503/504/429 (a foreign 400 is 502).
8. Scheduling: the Quartz job key is `JobId` — delete old keys once.
9. Commit the rewritten `docs/domain-map.md`; add the new one-line tests ([list](domain-as-spec.md#tests-the-rules-as-sentences)).

### From earlier 0.5 previews and from 0.4

The guide has a section per preview. Not seen by the compiler: void commands answer 200 instead of 204 and every body is the envelope (0.4); `MustBeValueObject` reports a missing value as `general.value.is-required`, and a value object's own "required" error is deleted (preview.4); clients read `success` and `errors[].code/message/field/details`.
