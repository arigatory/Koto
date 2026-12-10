# Koto.Api.AspNetCore

ASP.NET Core integration for Koto results: map a handler's `AppResult<T>` to the Koto **Envelope**
response from **Minimal APIs**, **MVC controllers** or any other ASP.NET Core host.
`Koto.Api.FastEndpoints` builds on this package.

## What you get

- `ToHttpResult()` / `ToHttpResultAsync()` — `AppResult<T>` → `IResult` (Minimal API)
- `ToActionResult()` / `ToActionResultAsync()` — `AppResult<T>` → `ActionResult<Envelope<T>>` (MVC)
- `KotoApiOptions` — the coarse error → HTTP status classifier and the guard mode
- `EnrichmentGuard` — fails fast (Development) when a handler forgot a fuller typed error
- `ServerError` — the error behind every 500 (`general.server.internal-error`)
- `KotoJson.UseStrictBinding()` — a non-nullable property of a request is required (`general.value.is-required` + `field`)
- `KotoExceptionResponse` / `UseKotoExceptionHandler()` — exceptions as the envelope: 500, mapped errors, 499 for an abandoned request

Only application results are accepted. A domain `Result<T>` has no `ToHttpResult`: returned from a
handler it becomes an `AppResult<T>` implicitly (see `Koto.Application`).

## The response

```json
HTTP 200
{ "success": true,  "result": { "id": "…" }, "errors": [], "correlationId": "0f3c…", "timestamp": "2026-11-08T02:11:03Z" }

HTTP 422
{ "success": false, "result": null,
  "errors": [ { "code": "identity.otp.too-many-attempts", "message": "Too many attempts.",
                "field": null, "details": { "retryAfterSeconds": 42 } } ],
  "correlationId": "0f3c…", "timestamp": "2026-11-08T02:11:09Z" }
```

Void commands respond `200` with `"result": null`. Failures are sent as `Envelope<object?>` — the same
keys with `result: null` — so `Envelope<T>` is the declared schema for the endpoint (`.Produces<Envelope<T>>()`
in Minimal API, automatic in `Koto.Api.FastEndpoints`) and OpenAPI documents real properties.
Non-JSON responses (files, streams) stay outside the envelope. `timestamp` comes from the registered `TimeProvider` (`TimeProvider.System` unless you
register another one before `AddKotoAspNetCore`).

## Quick start

```csharp
builder.Services.AddKotoAspNetCore(); // optional: o => o.Map("payments.gateway.failed", 502)
// ...
app.UseKotoExceptionHandler();        // exceptions and binding failures as the envelope
```

Minimal API:

```csharp
app.MapPost("/orders", (PlaceOrderCommand cmd, ICqrsDispatcher dispatcher, HttpContext ctx, CancellationToken ct)
    => dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(ctx))
   .Produces<Envelope<Guid>>();   // the raw id goes to the wire, not the OrderId
```

MVC controller:

```csharp
[HttpPost]
public Task<ActionResult<Envelope<Guid>>> Place(PlaceOrderCommand cmd, CancellationToken ct)
    => _dispatcher.SendAsync(cmd, ct).ToActionResultAsync(this);
```

## Status codes — a class for infrastructure, not a second error code

Clients react to `errors[].code`; the status exists for the machinery that never reads the body
(401 refresh flows, retries on 5xx, alerting, caches). So the mapping is coarse:

| Rule (in order) | Status |
|---|---|
| exact code from `Map(code, status)` | as configured |
| custom rules from `Map(error => status?)` | as configured |
| `*.not-found` | 404 |
| `*.already-*`, `*.conflict` | 409 |
| `*.unauthorized` | 401 |
| `*.forbidden` | 403 |
| `*.rate-limited` | 429 |
| `*.upstream-unavailable` / `*.upstream-timeout` / `*.upstream-failed` (a dependency failed, see Koto.Infrastructure.Http) | 503 / 504 / 502 |
| `general.*`, `validation.*`, error bound to a field | 400 |
| everything else | **422** (`FallbackStatusCode`) |

A failed result is a rule violation the client can act on — never 500. For several errors the
**first** one decides, and `Result.Combine` keeps the order you wrote. Customize:

```csharp
builder.Services.AddKotoAspNetCore(o => o
    .Map("payments.gateway.failed", StatusCodes.Status502BadGateway)
    .Map(e => e.Code.StartsWith("billing.", StringComparison.Ordinal) ? StatusCodes.Status402PaymentRequired : null));
```

Rules receive the `EnrichedError` wrapper; match on the original type through `Inner`:
`o.Map(e => e is EnrichedError { Inner: QuotaExceeded } ? 429 : null)`.

## Strict binding: the type of a command is its rule of presence

`AddKotoAspNetCore` makes request binding strict for Minimal APIs and MVC: a non-nullable property —
`string Reason`, `int Quantity`, a constructor parameter without a default — must be in the body and must not be
`null`; a nullable one (`string? Note`) may be absent. The handler never sees the `null`; the client gets 400 with
`general.value.is-required` bound to the field (`reason`, `lines[0].sku`). MVC answers through
`ApiBehaviorOptions.InvalidModelStateResponseFactory` (`KotoModelState.ToEnvelope`; other binding failures are
`general.request.malformed`); Minimal APIs throw binding failures (`RouteHandlerOptions.ThrowOnBadRequest`) to
`app.UseKotoExceptionHandler()`. Responses are not made strict. For your own `JsonSerializerOptions`:
`options.UseStrictBinding()`.

## Exceptions

Exceptions are for the unexpected. `app.UseKotoExceptionHandler()` answers them with the envelope and logs each once,
at the level it deserves:

| Exception | Status | Body | Log |
|---|---|---|---|
| mapped with `Map<TException>(e => error)` | from the error's code | the error | Information |
| `OperationCanceledException` while the client abandoned the request | 499 | none | Debug |
| a request body that failed strict binding | 400 | `general.value.is-required` per field | Debug |
| anything else | 500 | `general.server.internal-error` (no details) | Error |

```csharp
builder.Services.AddKotoAspNetCore(o => o
    .Map<DbUpdateConcurrencyException>(_ => new AggregateConflict(Attempts: 1)));   // general.aggregate.conflict → 409
```

The most specific mapped type wins. Map only what a client can act on; everything else stays a 500.
FastEndpoints hosts get the same handler from `app.UseKotoApi()`.

## EnrichmentGuard — the second level of the error contract

The compiler guarantees the data of the error record a handler constructs. The guard checks, at the
API boundary, that the handler did not forget the **fuller** type: when the scanned assemblies
(`AddKotoApplication`) contain a record deriving from `EnrichedError` whose constructor takes an
error of type `X` — `MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeMeetupId)` — a bare
`MeetupFull` reaching the response is a violation.

| Environment | Default |
|---|---|
| Development | throw `InvalidOperationException` |
| anything else, including hosts without `IHostEnvironment` | log a warning, send the response as is |

Override with `o.EnrichmentGuard = EnrichmentGuardMode.Off / Warn / Throw`.

## Upgrading from 0.5.0-preview.9

- Strict binding: a non-nullable property missing or `null` is a 400 `general.value.is-required` with `field`; make
  optional properties nullable. Minimal APIs need `app.UseKotoExceptionHandler()` for the envelope.
- `UseKotoExceptionHandler(ctx => …)` → `UseKotoExceptionHandler()`; `Map<TException>(e => error)` for exceptions a
  client can act on; an aborted request is 499 without a body.
- New status classes: `*.rate-limited` 429, `*.upstream-unavailable` 503, `*.upstream-timeout` 504,
  `*.upstream-failed` 502.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 replaces Problem Details with the `Envelope<T>` (void commands answer 200, not 204), renames `KotoHttpErrorOptions` to `KotoApiOptions` (`MapSuffix` / `MapPrefix` → `Map(rule)`), accepts only `AppResult<T>` in `ToHttpResult` / `ToActionResult`, and deletes `KotoProblemDetails`. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
