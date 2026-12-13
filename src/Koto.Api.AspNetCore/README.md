# Koto.Api.AspNetCore

ASP.NET Core integration for Koto results: map a handler's `AppResult<T>` to an HTTP answer — the result itself on
success, the Koto **Envelope** on a refusal — from **Minimal APIs**, **MVC controllers** or any other ASP.NET Core host.
`Koto.Api.FastEndpoints` builds on this package.

## What you get

- `ToHttpResult()` / `ToHttpResultAsync()` — `AppResult<T>` → `IResult`: `Ok<T>` (200), `NoContent` (204 for `AppResult`), the envelope on failure (Minimal API)
- `ToActionResult()` / `ToActionResultAsync()` — `AppResult<T>` → `ActionResult<T>`; `AppResult` → `IActionResult` (204) (MVC)
- `KotoApiOptions` — the coarse error → HTTP status classifier, the guard mode and the switch of the conditional GET
- A conditional GET: a success with a body answered to a GET carries an `ETag`, and a client that has it gets 304 ([below](#a-get-is-conditional)); `[NoConditionalGet]` turns it off for an endpoint
- `EnrichmentGuard` — fails fast (Development) when a handler forgot a fuller typed error
- `ServerError` — the error behind every 500 (`general.server.internal-error`)
- `KotoJson.UseStrictBinding()` — a non-nullable property of a request (and a `Dictionary<string, string>` value) is required (`general.value.is-required` + `field`)
- `UseKotoErrorResponses()` — exceptions as the envelope (500, mapped errors, 499 for an abandoned request) and the envelope for answers no endpoint wrote: 401 `general.request.unauthorized`, 403 `general.request.forbidden`, the 404 of an unknown route `general.route.not-found`, 405 `general.method.not-allowed`, 415 `general.media-type.unsupported`, 429 `general.request.rate-limited`, 503 `general.server.unavailable` (the rate limiter's default status), a bodiless 500 `general.server.internal-error`, another bodiless 4xx `general.request.refused` and another 5xx `general.server.failed` (both with the status in `details.status`) (records `NotSignedIn`, `NotAllowed`, `NoSuchRoute`, `MethodNotAllowed`, `MediaTypeNotSupported`, `TooManyRequests`, `ServiceUnavailable`, `RequestRefused`, `ServerError`, `ServerFailed`). `HEAD` and 304 get no body

Only application results are accepted. A domain `Result<T>` has no `ToHttpResult`: returned from a
handler it becomes an `AppResult<T>` implicitly (see `Koto.Application`).

## The response

```json
HTTP 200
{ "id": "…" }

HTTP 204

HTTP 422
{ "success": false, "result": null,
  "errors": [ { "code": "identity.otp.too-many-attempts", "message": "Too many attempts.",
                "field": null, "details": { "retryAfterSeconds": 42 } } ],
  "correlationId": "0f3c…", "timestamp": "2026-11-08T02:11:09Z" }
```

A success is the result itself ([ADR-041](https://github.com/arigatory/Koto/blob/main/adr/ADR-041-http-success-without-envelope.md)):
no time, no correlation id in its body, so two identical GETs answer the same bytes; a command without a value answers
`204`. Failures are sent as `Envelope<object?>` with `result: null` — declare `.Produces<T>()` and
`.Produces<Envelope<object?>>(400)` in Minimal API (automatic in `Koto.Api.FastEndpoints`). A result must not look like
the envelope (both `Success` and `Errors`): `ResultShapes.ShouldNotLookLikeTheEnvelope` in Koto.Testing checks it.
Non-JSON responses (files, streams) stay outside the envelope. `timestamp` comes from the registered `TimeProvider` (`TimeProvider.System` unless you
register another one before `AddKotoAspNetCore`).

## Quick start

```csharp
builder.Services.AddKotoAspNetCore(); // optional: o => o.Map("payments.gateway.failed", 502)
// ...
app.UseKotoErrorResponses();          // exceptions, binding failures and bodiless 4xx/5xx as the envelope
```

Minimal API:

```csharp
app.MapPost("/orders", (PlaceOrderCommand cmd, ICqrsDispatcher dispatcher, HttpContext ctx, CancellationToken ct)
    => dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(ctx))
   .Produces<Guid>();   // the raw id goes to the wire, not the OrderId
```

MVC controller:

```csharp
[HttpPost]
public Task<ActionResult<Guid>> Place(PlaceOrderCommand cmd, CancellationToken ct)
    => _dispatcher.SendAsync(cmd, ct).ToActionResultAsync(this);
```

## A GET is conditional

A success with a body that `ToHttpResult` or `ToActionResult` answers to a GET carries a weak `ETag` computed from the
bytes of the body and `Cache-Control: private, no-cache`
([ADR-046](https://github.com/arigatory/Koto/blob/main/adr/ADR-046-conditional-get.md)); a request whose
`If-None-Match` names that tag (or `*`) gets `304 Not Modified` without a body, with the same two headers. The client
keeps the answer and asks before every reuse; the endpoint still runs, what is saved is the body on the wire.

```csharp
app.MapGet("/customers/{id}/orders", (Guid id, ICqrsDispatcher dispatcher, HttpContext ctx, CancellationToken ct)
    => dispatcher.QueryAsync(new GetCustomerOrdersQuery(id), ct).ToHttpResultAsync(ctx));   // 200 + ETag, or 304

app.MapGet("/orders/export", …).WithMetadata(new NoConditionalGetAttribute());              // not this one

[HttpGet("export")] [NoConditionalGet]                                                       // MVC: an action or a controller
public Task<ActionResult<OrdersExport>> Export(CancellationToken ct) => …

builder.Services.AddKotoAspNetCore(o => o.ConditionalGet = false);                           // the whole service
```

A refusal, a `204` and an answer to another method are not touched; a `Cache-Control` the endpoint set itself stays,
and an answer that already has an `ETag` is left alone. The body is held in memory until the tag is known, so an
endpoint with a large or streamed answer turns it off. In a routed GET `ToHttpResult` returns a wrapper of `Ok<T>` with
the same value and status (`IValueHttpResult<T>`, `IStatusCodeHttpResult`), and `ToActionResult` an `OkObjectResult` of
a derived type, so the filters of MVC see it as before; outside a routed request (a unit test over a bare
`HttpContext`) both return `Ok<T>` and `OkObjectResult` themselves.

## Steps around a command and a command with an outcome

In Minimal API and MVC the step before the command is the code before `SendAsync`, the step after it is the code after
the `await` (an exception there must not change the answer: the command has committed). What the step before takes
and must give back whatever happens goes to `HttpContext.Response.RegisterForDispose(…)`.

A command that succeeds with an `Outcome` (Koto.Domain) is answered with `answer:` — what the client hears for each
outcome: a value (200), `NoBody.Value` (204) or an error (the envelope). A refusal of the command is answered as it is.

```csharp
app.MapPost("/sign-in", async (SignInCommand command, ICqrsDispatcher dispatcher, HttpContext http, CancellationToken ct) =>
    await dispatcher.SendAsync(command, ct).ToHttpResultAsync(http, answer: SignInAnswers.Answer));

public static class SignInAnswers
{
    public static AppResult<TokenPairDto> Answer(SignInOutcome outcome) => outcome switch
    {
        SignedIn signedIn => signedIn.Tokens.ToDto(),
        WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}
```

MVC: `.ToActionResultAsync(this, answer: Answer)`. Write the answer as a method: the compiler infers `TResult` from it,
checks that it names every outcome (`KOTO009`), and the domain map reads it (a lambda in a method of a class is read
too). Mapping an outcome without `answer:` does not compile (`KOTO010`); at run time an outcome sent as a success body
throws (500) instead of reaching the client.

## Status codes — a class for infrastructure, not a second error code

Clients react to `errors[].code`; the status exists for the machinery that never reads the body
(401 refresh flows, retries on 5xx, alerting, caches). So the mapping is coarse:

| Rule (in order) | Status |
|---|---|
| exact code from `Map(code, status)` | as configured |
| custom rules from `Map(error => status?)` | as configured |
| the codes the library makes up by itself, by the whole code: `general.method.not-allowed`, `general.media-type.unsupported`, `general.server.internal-error`, `general.server.failed`, `general.server.unavailable`, `general.response.empty`, `general.remote.unknown-error` | 405, 415, 500, 500, 503, 502, 502 |
| `*.not-found` | 404 |
| `*.already-*`, `*.conflict` | 409 |
| `*.unauthorized` | 401 |
| `*.forbidden` | 403 |
| `*.rate-limited` | 429 |
| `*.upstream-unavailable` / `*.upstream-timeout` / `*.upstream-failed` (a dependency failed, see Koto.Infrastructure.Http) | 503 / 504 / 502 |
| `general.*`, `validation.*` — a request not understood | 400 |
| everything else | **422** (`FallbackStatusCode`) |

The library's own codes are matched whole, never by their ending: a domain's `game.phase.not-allowed` or
`knowledge.document.unsupported` is a refusal (422). Every code the library sends by itself leaves with the status the
classifier gives it, so the domain map and a client's retry policy read the status the response carries.

Only the code decides: a field (`ForField`) does not change the status, so a refusal of the domain bound to a field is
422. A failed result is a rule violation the client can act on — never 500. For several errors the
**first** one decides, and `Result.Combine` keeps the order you wrote. Customize:

```csharp
builder.Services.AddKotoAspNetCore(o => o
    .Map("payments.gateway.failed", StatusCodes.Status502BadGateway)
    .Map(e => e.Code.StartsWith("billing.", StringComparison.Ordinal) ? StatusCodes.Status402PaymentRequired : null));
```

Rules receive the `EnrichedError` wrapper; match on the original type through `Inner`:
`o.Map(e => e is EnrichedError { Inner: QuotaExceeded } ? 429 : null)`.

## Strict binding: the type of a command is its rule of presence

`AddKotoAspNetCore` makes request binding strict for Minimal APIs and MVC. The type says what must be there:

| In the command | Left out of the body or `null` |
|---|---|
| `string Reason`, `int Quantity` (constructor parameter without a default) | 400 `general.value.is-required`, `field: reason` |
| `string? Note`, `int? Copies` — with or without `= null` | fine, the handler gets `null` |
| `List<string> Tags` with a `null` element | 400 `general.value.is-required`, `field: tags[1]` |
| `List<string?> Labels` with a `null` element | fine |
| `public required string Title { get; init; }` | 400, `field: title` |
| `public string Name { get; init; } = default!;` | 400, `field: name` — the type does not allow the `null` it would hold |
| `public int Version { get; init; }` | fine, the initializer's value — say `required` if it must be sent |

Paths name the place at any depth (`lines[0].sku`, `items[1].tags[2]`). A body that cannot be read answers the same
in every Koto host, FastEndpoints included: a value of the wrong type is `general.request.malformed` bound to its field
(`{"reason":5}` → `field: reason`); a document that is not JSON (`{"reason":`) is `general.request.malformed` without
a field. The serializer's own message is not sent to the client.

The same rule holds outside the body — the route, the query string, a header — in every host: a non-nullable value the
request leaves out (`GET /orders?page=2` for `string status`, `int page` without a default, `[FromHeader(Name = "X-Tenant")]
string tenant`) is 400 `general.value.is-required` with its field (`status`, `page`, `x-Tenant`: fields are camelCase on
the wire); a value that is there but not of its type (`page=x`, an unknown enum name) is `general.request.malformed` with
its field; `string? note` and `int pageSize = 20` stay optional. Minimal APIs read it from the endpoint's parameters
(`IParameterBindingMetadata`, `[AsParameters]` included), MVC from the model state — a non-nullable value type without a
default is required there too (`IsBindingRequired`).

MVC answers through `ApiBehaviorOptions.InvalidModelStateResponseFactory` (`KotoModelState.ToEnvelope`); Minimal APIs
throw binding failures (`RouteHandlerOptions.ThrowOnBadRequest`) to `app.UseKotoErrorResponses()`. Responses are
not made strict. For your own `JsonSerializerOptions`: `options.UseStrictBinding()`; to answer a `JsonException` the
same way: `KotoJson.ErrorsFor(exception)`.

## Exceptions

Exceptions are for the unexpected. `app.UseKotoErrorResponses()` answers them with the envelope and logs each once,
at the level it deserves:

| Exception | Status | Body | Log |
|---|---|---|---|
| mapped with `Map<TException>(e => error)` | from the error's code | the error | Information |
| `OperationCanceledException` while the client abandoned the request | 499 | none | Debug |
| a request body that could not be bound | 400 | `general.value.is-required` per field, or `general.request.malformed` | Debug |
| a Minimal API route, query or header value missing or not of its type | 400 | `general.value.is-required` / `general.request.malformed` with the field | Debug |
| another `BadHttpRequestException` (413 body too large…) | its status | the error of that status (`general.request.refused`) | Debug |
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

## Upgrading from 0.5.0-preview.11

- A success with a body answered to a GET carries an `ETag` and `Cache-Control: private, no-cache`, and a request that
  names the tag in `If-None-Match` gets `304 Not Modified` ([A GET is conditional](#a-get-is-conditional)). Nothing to
  change in the code. Turn it off with `[NoConditionalGet]` or `o.ConditionalGet = false`. Guide:
  [From 0.5.0-preview.11 to preview.12](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview11-to-preview12).

## Upgrading from 0.5.0-preview.9

- `ToHttpResult(Async)` / `ToActionResult(Async)` take `answer:` for a command with an `Outcome`; `NoBody` answers 204.
  `ToHttpResult` on an outcome without `answer:` no longer compiles (`KOTO010`).
- Strict binding: a non-nullable property missing or `null` is a 400 `general.value.is-required` with `field`; make
  optional properties nullable (`string? Note` may be absent with or without `= null`). `List<string>` refuses `null`
  elements and `Dictionary<string, string>` refuses `null` values, a non-nullable `init` property left `null` is
  required. Minimal APIs need `app.UseKotoErrorResponses()` for the envelope.
- A success is the result itself, a void command answers 204: `ToHttpResult` gives `Ok<T>` / `NoContent`,
  `ToActionResult` gives `ActionResult<T>` / `IActionResult`; `ResolveStatusCode(AppResult)` on success is 204.
  Refusals are unchanged.
- A field-bound domain refusal answers 422, not 400 (`ErrorHttpStatus.Of(code)`).
- `UseKotoExceptionHandler()` is `UseKotoErrorResponses()`: it also answers 401/403/404/405/415/429 with the envelope.
- A body of the wrong shape is `general.request.malformed` in every host: with `field` for a value of the wrong type,
  without one for a document that is not JSON; the message does not repeat the serializer's.
- `UseKotoExceptionHandler(ctx => …)` → `UseKotoErrorResponses()`; `Map<TException>(e => error)` for exceptions a
  client can act on; an aborted request is 499 without a body.
- New status classes: `*.rate-limited` 429, `*.upstream-unavailable` 503, `*.upstream-timeout` 504,
  `*.upstream-failed` 502.
- A route, query or header value a Minimal API or MVC endpoint needs and the request leaves out is 400
  `general.value.is-required` with its field (was `general.request.malformed` without one in Minimal APIs); in MVC a
  non-nullable value type without a default (`[FromQuery] int page`) is now required — give it a default
  (`int page = 1`) or make it `int?` if it may be absent.
- `ErrorHttpStatus.Of` knows the library's own answers by their whole code: `general.method.not-allowed` 405,
  `general.media-type.unsupported` 415, `general.server.internal-error` 500 (all were 400). A bodiless 503 is
  `general.server.unavailable`, another bodiless 5xx (501, 502, 504…) `general.server.failed` with the status in
  `details.status`, classified 500 (both were `general.server.internal-error`). `general.response.empty` and
  `general.remote.unknown-error` of Koto.Infrastructure.Http are 502 (were 400).

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 replaces Problem Details with the `Envelope<T>` of a refusal (a success stays the bare result, a void command 204), renames `KotoHttpErrorOptions` to `KotoApiOptions` (`MapSuffix` / `MapPrefix` → `Map(rule)`), accepts only `AppResult<T>` in `ToHttpResult` / `ToActionResult`, and deletes `KotoProblemDetails`. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
