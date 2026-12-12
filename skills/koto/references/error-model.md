# Errors, results and the envelope (Koto 0.5.0-preview.10)

One failure travels as a value from the aggregate to the client. Three layers, one shape on the wire.

| Layer | Returns | Error type | Package |
|---|---|---|---|
| Domain | `Result` / `Result<T>` | `Error` — abstract, every error is a record | Koto.Domain |
| Application (handlers, dispatcher) | `AppResult` / `AppResult<T>` | `EnrichedError` — `Inner` + `Field` + `Details` | Koto.Application |
| API | HTTP: the result itself, a refusal as `Envelope<T>`; SignalR, Kafka reply: `Envelope<T>` | `EnvelopeError` `{ code, message, field, details }` | Koto.Application (`Envelope`), Koto.Api.* (HTTP status) |

## 1. Define errors as records

```csharp
public sealed record OrderNotFound(Guid OrderId) : Error("shop.order.not-found", "There is no such order.");
```

- `Error` is abstract; code `context.entity.problem`, ≥3 kebab-case segments (`KOTO003`/`KOTO004` check it; `ErrorCatalog.ShouldBeValid` — uniqueness).
- The record's properties are `details` on the wire, camelCase; a `StronglyTypedId` is sent as its value.
- `Errors.General` (create with `new`): `ValueIsRequired()`, `InvalidLength(Min, Max)`, `CollectionIsTooSmall(Min, Actual)`, `CollectionIsTooLarge(Max, Actual)`. No shared "not found"; prefer a record of your own.
- `Message` is `init`-able: `new OrderNotFound(id) { Message = "…" }`. No `Field` on a domain error, no `ErrorType` enum.

## 2. Results in the domain

- Into `Result<T>` convert implicitly: a `T`, an error record, `other.Errors`. Into `Result`: an error record, `other.Errors`; success is `Result.Ok`. No `Unit`, no `Success()`.
- `Result.Combine(Email.Create(a), Name.Create(b))` collects **all** errors and gives a tuple. Collections: `Result.Traverse(items, Item.Create)`, `Result.Sequence(results)`, `Result.TraverseAsync(items, CreateAsync, FailureMode.FailFast, ct)`.
- `result.Errors` is every error, `FirstError` a headline for logs; `.Value` after a check (`KOTO005`).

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

Binding comes first: `T` must be sent (body, route, query string), `T?` may be absent (a value-type property outside the constructor is checked only when marked `required`: `public required int Quantity { get; init; }`), an unreadable body is `general.request.malformed`. The handler parses the values it needs (`if (email.IsFailure) return email.Errors.ForField(nameof(command.Email));`). A validator covers what never reaches the domain, and `ValidationBehavior` answers one error per failure, bound to its field:

| Rule | Answer |
|---|---|
| `MustBeValueObjectOrNull(Phone.Create)` | absent is fine; a present value keeps the factory's record (`shop.phone.malformed`) |
| `MustBeValueObject(Email.Create)` | required and parsed — only when the handler does not parse it itself |
| plain FluentValidation | `validation.<rule>.failed` (`validation.not-empty.failed`) with `details.rule` |
| `Must(…)` / `MustAsync(…)` | always `.WithErrorCode("shop.order.too-big")` — a full code is kept |

## 5. On the wire: the result, or the envelope of a refusal

```json
HTTP 200  { "id": "7c9e…" }          HTTP 204
HTTP 409  { "success": false, "result": null, "errors": [ { "code": "shop.order.already-cancelled",
            "message": "…", "field": null, "details": { "orderId": "7c9e…" } } ], "correlationId": "0f3c…", "timestamp": "…" }
```

- On HTTP a success is the result itself (a void command: 204); only a refusal is the envelope. `details` is the record properties of the whole chain; `field` is camelCased.
- Return `Guid`, a DTO record, `PagedList<T>` — not a typed id or an aggregate; never a type with both `Success` and `Errors` (`ResultShapes.ShouldNotLookLikeTheEnvelope`).
- Minimal API / MVC: `dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(httpContext)` / `.ToActionResultAsync(this)`. Other transports: `appResult.ToEnvelope(timeProvider.GetUtcNow(), correlationId)` is the whole answer.

### HTTP status — a coarse class (`ErrorHttpStatus`, the same for the API and the domain map)

| Rule (first match; with several errors the first error decides) | Status |
|---|---|
| `Map("payments.gateway.failed", 502)` — exact code | as configured |
| `Map(e => e.Code.StartsWith("billing.", StringComparison.Ordinal) ? 402 : null)` — custom rule | as configured |
| code ends with `.not-found` | 404 |
| code contains `.already-` or ends with `.conflict` (`general.aggregate.conflict` after the command repeats ran out) | 409 |
| code ends with `.unauthorized` / `.forbidden` | 401 / 403 |
| code ends with `.rate-limited` / `.upstream-unavailable` / `.upstream-timeout` / `.upstream-failed` | 429 / 503 / 504 / 502 |
| Koto's own codes, by the whole code: `general.method.not-allowed`, `general.media-type.unsupported`, `general.server.internal-error` / `general.server.failed`, `general.server.unavailable`, `general.response.empty` / `general.remote.unknown-error` (a domain's `*.not-allowed` stays 422) | 405, 415, 500, 503, 502 |
| code starts with `general.` or `validation.` — a request not understood; a `field` does not change the status | 400 |
| anything else — a business rule said no | 422 (`FallbackStatusCode`) |
| an exception mapped with `Map<TException>(e => error)` | the status of that error's code |
| a request aborted by the client | 499, no body |
| an answer no endpoint wrote (401, 403, unknown route, 405, 415, 429, 500, 503) | its own status and code; another 4xx `general.request.refused`, 5xx `general.server.failed` (`details.status`) |
| any other exception (`UseKotoApi` / `UseKotoErrorResponses`) | 500 |

Configure with `AddKotoApi(o => o.Map(...))` / `AddKotoAspNetCore(o => o.Map(...))`. Map an exception only when a client can act on it.

## 6. Clients

- Branch on the status: 2xx is the result (204: none), 4xx/5xx the envelope — switch on `errors[].code`, read `details`, show `message` at the input named by `field`, the rest globally. One helper: `if (res.ok) return res.status === 204 ? undefined : res.json(); throw toEnvelope(await res.json().catch(() => null), res.status)` — a body that is not an envelope (a proxy's page) becomes an error from the status.
- Another Koto service: `ServiceHttpClient.ReadResultAsync<T>(Http.GetAsync(…, ct), ct)` → `Result<T>` ([dotnet-service.md](dotnet-service.md#calling-another-service)).

## 7. Tests

`BeSuccess()` (`.Which` is the value), `BeFailureWith<OrderNotFound>().Which…` (looked up inside the `EnrichedError`),
`HaveValue(x)`, `HaveError<TError>()` (any position), `HaveErrorForField("email")`, by code
`BeFailureWith("shop.email.malformed")`, `HaveErrors("a", "b")`.

## Migration

`docs/migrations/0.4-to-0.5.md` in the Koto repo, a section per preview, with what the compiler does not catch. Bump
every Koto package at once, build, start once, run the tests, do what they say.
