# Koto.Api.FastEndpoints

FastEndpoints integration for Koto DDD building blocks. Builds on **Koto.Api.AspNetCore**
(the `Envelope<T>` of a refusal, `KotoApiOptions` status classifier, `EnrichmentGuard`).

## What's included

| Type | Purpose |
|---|---|
| `CommandEndpoint<TCommand>` | Dispatches a void command → 204 without a body |
| `CommandEndpoint<TCommand, TResult>` | Dispatches a result command → 200 with the result |
| `QueryEndpoint<TQuery, TResult>` | Dispatches a query → 200 with the result; to a GET with an `ETag`, and 304 without a body for a client that has it ([below](#a-get-is-conditional)) |
| `MappedCommandEndpoint<TRequest, TCommand[, TResult]>` | Maps an HTTP request DTO to a command via `ToCommand` — keeps server-derived fields out of the wire contract |
| `CommandEndpoint<TCommand, TOutcome, TResult>`, `MappedCommandEndpoint<TRequest, TCommand, TOutcome, TResult>` | A command that succeeds with an `Outcome` (Koto.Domain): `Answer(outcome)` says what the client hears for each — the `TResult` with 200, `NoBody` with 204, or an error |
| `CheckAsync` / `AfterAsync` on every command endpoint | The steps of the HTTP boundary around the command: before it (a refusal is the answer), after it (sees the command and its result) |
| `MappedQueryEndpoint<TRequest, TQuery, TResult>` | Maps an HTTP request DTO to a query via `ToQuery` |
| `UseKotoFastEndpoints()` / `MapKotoFastEndpoints()` | `UseFastEndpoints` with binding and validator failures rendered as the envelope, strict binding (a non-nullable property is required, in the body or, for a request without one, in the route and query string), and commands/queries with nothing in the body (no properties, or route-only) accepted without one |
| `ClaimsPrincipalExtensions.GetUserId()` | Reads the user id from the `NameIdentifier` claim (`TryGetUserId` for the no-throw path) |
| `CorrelationIdMiddleware` | Takes `X-Correlation-ID` (or the request's trace id) into `CorrelationContext` (Koto.Application), echoes it in the response header and in every envelope |
| `UseKotoApi()` | Correlation id + `UseKotoErrorResponses()` (Koto.Api.AspNetCore): 500 envelope for the unexpected, mapped exceptions as their errors, 499 for an abandoned request, and the envelope for answers no endpoint wrote (401, 403, unknown route 404, 405, 415, 429) |

A Koto endpoint answers the result itself (200) or 204 for a command without a value
([ADR-041](https://github.com/arigatory/Koto/blob/main/adr/ADR-041-http-success-without-envelope.md)); a refusal is the
envelope with the status chosen by `KotoApiOptions` (404 / 409 / 400 / 422 …), `success: false` and **all** errors.
The base classes declare the result (or 204) for success and `Envelope<object?>` for failures, so the generated OpenAPI
matches what is sent.

## Setup

```csharp
// Program.cs
builder.Services.AddKotoApi();          // Koto.Api.AspNetCore + correlation id + error responses
// Or customize the error → status classifier and answer known exceptions with errors of the catalog:
builder.Services.AddKotoApi(o => o
    .Map("payments.gateway.failed", 502)
    .Map<DbUpdateConcurrencyException>(_ => new AggregateConflict(Attempts: 1)));   // general.aggregate.conflict → 409
builder.Services.AddFastEndpoints();
// ... other services

var app = builder.Build();
app.UseKotoApi();                        // correlation id middleware + error responses
app.UseKotoFastEndpoints();              // instead of UseFastEndpoints(): binding errors in the envelope too
app.Run();
```

## Implementing an endpoint

`HandleAsync` is sealed on all base endpoints — you write `Configure()`, and the steps around the command when the
HTTP boundary has work of its own ([below](#steps-around-the-command)):

```csharp
// Void command → 204
public class DeleteOrderEndpoint : CommandEndpoint<DeleteOrderCommand>
{
    public override void Configure()
    {
        Delete("/orders/{id}");
        AllowAnonymous();
    }
}

// Command with result → 200 "7c9e…"
// The result type is what goes to the wire: return the Guid of a new order, not its OrderId.
public class PlaceOrderEndpoint : CommandEndpoint<PlaceOrderCommand, Guid>
{
    public override void Configure() => Post("/orders");
}

// Query → 200 with the OrderDto / 404 (*.not-found) with the envelope
public class GetOrderEndpoint : QueryEndpoint<GetOrderQuery, OrderDto>
{
    public override void Configure()
    {
        Get("/orders/{id}");
        AllowAnonymous();
    }
}
```

## A GET is conditional

A query endpoint answers a GET with the result, an `ETag` and `Cache-Control: private, no-cache`
([ADR-046](https://github.com/arigatory/Koto/blob/main/adr/ADR-046-conditional-get.md)); a client that sends the tag
back in `If-None-Match` gets `304 Not Modified` without a body while the answer is the same:

```http
GET /customers/7c9e…/orders
200 OK
ETag: W/"q2c0mYzq9xNq1uXkq0mJ8A"
Cache-Control: private, no-cache
{ "customerId": "7c9e…", "placed": 2, "open": 1, "cancelled": 1, "lastPlacedAt": "2026-11-29T12:01:00+00:00" }

GET /customers/7c9e…/orders
If-None-Match: W/"q2c0mYzq9xNq1uXkq0mJ8A"
304 Not Modified
ETag: W/"q2c0mYzq9xNq1uXkq0mJ8A"
Cache-Control: private, no-cache
```

<!-- snippet:koto/conditional-get-test -->
```csharp
[Fact]
public async Task A_client_that_has_the_answer_is_not_sent_it_again_until_it_changes()
{
    var ann = await (await _http.PostAsJsonAsync("/customers", new { email = $"{Guid.NewGuid():N}@example.com" })).Content.ReadFromJsonAsync<Guid>();

    var first = await _http.GetAsync($"/customers/{ann}/orders");
    first.StatusCode.Should().Be(HttpStatusCode.OK);
    (await first.Content.ReadFromJsonAsync<CustomerOrders>())!.Placed.Should().Be(0);

    // The client sends the tag it has: nothing changed, so there is no body to send.
    var again = await Get($"/customers/{ann}/orders", ifNoneMatch: first.Headers.ETag!.ToString());
    again.StatusCode.Should().Be(HttpStatusCode.NotModified);
    (await again.Content.ReadAsByteArrayAsync()).Should().BeEmpty();

    // An order is placed: the read model is refreshed in its transaction, and the same tag now gets the new answer.
    (await _http.PostAsJsonAsync("/orders", new { customerId = ann, lines = new[] { new { product = "Green tea", quantity = 1 } } }))
        .StatusCode.Should().Be(HttpStatusCode.OK);
    var changed = await Get($"/customers/{ann}/orders", ifNoneMatch: first.Headers.ETag.ToString());
    changed.StatusCode.Should().Be(HttpStatusCode.OK);
    (await changed.Content.ReadFromJsonAsync<CustomerOrders>())!.Placed.Should().Be(1);
    changed.Headers.ETag.Should().NotBe(first.Headers.ETag);
}
```
<!-- /snippet -->

- The tag is computed from the bytes of the body (SHA-256, its first 16 bytes), so nothing in the query or its result
  has to carry a version. It is weak: a proxy that compresses the answer changes its bytes, not its meaning, and
  `If-None-Match` compares tags weakly. `*` matches any answer.
- `private, no-cache`: only the client keeps the answer, and it asks before every reuse. A browser does that by itself;
  the query still runs on the server, what is saved is the body on the wire and the work of reading it again.
- A refusal (the envelope), a `204`, an answer to another method (a query sent with `Post`) are sent as before. A
  `Cache-Control` the endpoint set itself stays; an answer that already has an `ETag` is left alone.
- The body is held in memory until the tag is known. Turn it off for an endpoint whose answer is large or must not be
  kept by the client, and for the whole service:

```csharp
[NoConditionalGet]                                             // this endpoint
public sealed class ExportOrdersEndpoint : QueryEndpoint<ExportOrdersQuery, OrdersExport> { … }

builder.Services.AddKotoApi(o => o.ConditionalGet = false);    // the whole service
```

A client on another origin that reads `ETag` or sets `If-None-Match` itself needs both allowed by CORS; a browser
checking its own cache does not.

## Commands and queries without parameters

A command or query with no properties is a valid request model — `UseKotoFastEndpoints()` /
`MapKotoFastEndpoints()` turn on FastEndpoints' `AllowEmptyRequestDtos` and drop the default
`application/json` requirement for such endpoints, so a bodyless call works:

```csharp
public sealed record GetHealthQuery : IQuery<HealthDto>;
public sealed record RebuildIndexCommand : ICommand;

public sealed class RebuildIndexEndpoint : CommandEndpoint<RebuildIndexCommand>
{
    public override void Configure() => Post("/index/rebuild");   // POST with no body → 204
}
```

The same holds when every property of the command comes from the route — there is still no body to send:

```csharp
public sealed record ApproveSignalCommand(Guid SignalId) : ICommand;

public sealed class ApproveSignalEndpoint : CommandEndpoint<ApproveSignalCommand>
{
    public override void Configure() => Post("/signals/{signalId}/approve");   // POST with no body → 204
}
```

An endpoint with at least one property that is not a route parameter (in every route of the endpoint) is
unchanged: a `POST` still needs `Content-Type: application/json`.
A client that sends `Content-Type: application/json` on every request (a `fetch` helper) is answered as if the header
were not there when the body is empty and none is expected — a GET, HEAD, DELETE or OPTIONS, or a request whose every
property comes from the route or the query string: the route and the query string bind as usual, a missing value is
`general.value.is-required` with its field. An empty body where one is expected stays `general.request.malformed`.
A host that assigns `Config.Endpoints.Configurator` in `UseKotoFastEndpoints(c => …)` keeps this: its configurator
runs after Koto's instead of replacing it.

## Server-derived fields (claims, route, tenant)

When a command/query carries fields that must come from the server (the caller's user id, tenant,
correlation id) and **must not** be bindable from the request body, use the mapped endpoints. The
request DTO omits those fields; `ToCommand`/`ToQuery` builds the command from the request **and** the
endpoint context (`User`, `Route<T>()`, headers):

```csharp
public sealed record SubmitJudgmentRequest(Guid SubmissionId, int GoeScore); // no JudgeId on the wire
public sealed record SubmitJudgmentCommand(Guid JudgeId, Guid SubmissionId, int GoeScore) : ICommand<JudgmentDto>;

public sealed class SubmitJudgmentEndpoint
    : MappedCommandEndpoint<SubmitJudgmentRequest, SubmitJudgmentCommand, JudgmentDto>
{
    public override void Configure() { Post("/api/v1/judgments"); Policies("IsJudge"); }

    protected override SubmitJudgmentCommand ToCommand(SubmitJudgmentRequest r) =>
        new(JudgeId: User.GetUserId(), r.SubmissionId, r.GoeScore); // JudgeId from claims, not the body
}
```

Prefer the plain `CommandEndpoint`/`QueryEndpoint` when the request **is** the command (no server-derived
fields). `HandleAsync` is sealed on the mapped variants — you only implement `Configure` and `ToCommand`/`ToQuery`.

## Steps around the command

Every command endpoint (`CommandEndpoint<…>`, `MappedCommandEndpoint<…>`) has two virtual steps, empty by default:

- `CheckAsync(command, ct)` runs before the command. A refusal is the answer and the command is not sent: a limit by the
  client's address, a full queue. The mapped forms pass the command `ToCommand` built.
- `AfterAsync(command, result, ct)` runs after the command — after its commit — and before the answer is sent. It sees
  the command and its result, a success or a refusal: count a wrong password, give a place back. An exception here is
  logged as an error and the answer stays as it is: the command has already committed.

```csharp
public sealed class LoginEndpoint(AttemptGuard guard) : CommandEndpoint<SignInCommand, TokenPair>
{
    private Attempt? _attempt;   // an endpoint lives for one request: the steps share its fields

    public override void Configure() => Post("/auth/login");

    protected override async Task<AppResult> CheckAsync(SignInCommand command, CancellationToken ct)
    {
        var admission = await guard.AdmitSignInAsync(command.Email, HttpContext.Connection.RemoteIpAddress, ct);
        if (admission.Refusal is { } refusal) return refusal;                      // 429, the command is not sent

        _attempt = new Attempt(guard, admission);
        HttpContext.Response.RegisterForDisposeAsync(_attempt);                    // the command throws: given back
        return AppResult.Ok;
    }

    protected override Task AfterAsync(SignInCommand command, AppResult<TokenPair> result, CancellationToken ct) =>
        _attempt!.SettleAsync(result.IsSuccess || result.FirstError.Inner is EmailIsNotConfirmed, ct);
}
```

`AfterAsync` does not run when the command throws. What `CheckAsync` took and must give back whatever happens — a place
in a limiter, a lease — goes to `HttpContext.Response.RegisterForDispose(…)` / `RegisterForDisposeAsync(…)`: ASP.NET
Core disposes it when the response is done, after an exception too; `AfterAsync` only marks what to keep.

Not for the steps: a sequence of commands, calls to other services that need compensation, anything that must survive
a crash of the process — that is an integration event or a saga. A single call with no effect on the database (a counter
in Redis, a limiter) fits. The step after runs after the commit, so it is never part of the rule itself.

### A command with an outcome

When every ending of a command must commit — a wrong password that still counts the attempt, a reused refresh token
that still ends the session — the command succeeds with an **outcome** (`Koto.Domain.Outcome`), and the endpoint answers
each outcome:

```csharp
public abstract record SignInOutcome : Outcome;                                  // the domain
public sealed record SignedIn(TokenPair Tokens) : SignInOutcome;
public sealed record WrongPassword(int AttemptsLeft) : SignInOutcome;

public sealed class SignInEndpoint : CommandEndpoint<SignInCommand, SignInOutcome, TokenPairDto>
{
    public override void Configure() => Post("/sign-in");

    protected override AppResult<TokenPairDto> Answer(SignInOutcome outcome) => outcome switch
    {
        SignedIn signedIn => signedIn.Tokens.ToDto(),                             // 200 with the DTO
        WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),          // the envelope, status by the code
        _ => throw Outcome.Unanswered(outcome),
    };
}
```

- `Answer` is a pure mapping: no calls, no state. The steps belong to `CheckAsync` / `AfterAsync`, which sees the
  outcome itself (`AppResult<TOutcome>`). A refusal of the command is answered as it is, without `Answer`.
- `NoBody` (Koto.Api.AspNetCore) for `TResult` answers 204: `OtpSent => NoBody.Value`.
- The compiler checks that `Answer` names every concrete outcome (`KOTO009`; `_` does not count — it is there only to
  close the switch — and neither does an abstract outcome between them: `AccountLocked or AccountDisabled =>`) and that an outcome never goes out through `CommandEndpoint<TCommand, TResult>` (`KOTO010`). A
  concrete outcome is `sealed` and lives in the assembly of its base, where KOTO009 looks for the outcomes. At run time
  `Outcome.Unanswered(outcome)` answers 500 with the outcome in the log, and an outcome sent as a success body is 500,
  never the outcome itself.
- The domain map lists the outcomes of a command and the refusals of its endpoint (`CheckAsync`, `Answer`) as answers
  from `endpoint`; pass the API assembly to `DomainMap` to see them.

## The type of a command is its rule of presence

`UseKotoFastEndpoints()` binds strictly: a non-nullable property — `string Reason`, `int Quantity`, a list, an element
of `List<string>`, a non-nullable `init` property — must be in the body and must not be `null`; a nullable one
(`string? Note`, with or without `= null`) may be absent. A request that leaves one out is answered with 400 before
the command is dispatched:

```json
{ "success": false, "result": null,
  "errors": [ { "code": "general.value.is-required", "message": "A value is required.", "field": "reason", "details": {} } ], … }
```

Nested values are named by their path (`lines[1].sku`, `tags[1]`). A value the request carries in the route
(`POST /orders/{orderId}/cancel` with `record CancelOrderCommand(Guid OrderId, string Reason)`) or in the query string
(`POST /search?dryRun=true` with `record SearchCommand(string Text, bool DryRun)`), and a property with a
FastEndpoints binding attribute (`[FromClaim]`, `[FromHeader]`, `[QueryParam]`, …), is not required in the body —
FastEndpoints fills it after the body. A request without a body (a GET, a command only from the route) is checked
against the route and the query string the same way: `record FindOrdersQuery(OrderStatus? Status, int Page, int PageSize)`
without `page` is `general.value.is-required` with `field: "page"`; `T?`, a parameter with a default value and a property
with a binding attribute may be absent. A `null` body is `general.request.malformed`. Responses are not affected. The full table of what the type says is in Koto.Api.AspNetCore's README.

## Binding and validator failures

FastEndpoints' own failures (JSON binding, `Validator<TRequest>` rules) are sent through the same
envelope with status 400: a failure carrying a Koto `Error` in `CustomState` (`MustBeValueObject`)
keeps its code, any other rule gets a code of its own — `validation.not-empty.failed` — with `details.rule`. A body
that cannot be read answers as in Minimal APIs and MVC: a value of the wrong type — in the body, the route or the query
string — is `general.request.malformed` bound to its field, a document that is not JSON is `general.request.malformed`
without a field. The `field` is camelCased
per path segment (`items[0].name`), matching the JSON property names.

## Vertical slices: `ICommand` is Koto's

FastEndpoints has its own `ICommand`, `ICommand<TResult>` and `ICommandHandler<…>` (its command bus), so a file that
imports both `FastEndpoints` and `Koto.Application` at the same level does not compile (`CS0104: 'ICommand' is an
ambiguous reference`). A slice — command, validator, handler and endpoint in one file — needs nothing from the
`FastEndpoints` namespace: the endpoint base classes live in `Koto.Api.FastEndpoints.Endpoints`, and `Configure()`
calls their own methods. Import Koto's namespaces only, and reach a FastEndpoints type through an alias:

```csharp
using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using FE = FastEndpoints;            // only if the slice needs FE.Validator<T>, FE.EmptyRequest, …

public sealed record ArchiveNoteCommand(Guid NoteId, string Reason) : ICommand;   // Koto's ICommand
public sealed class ArchiveNoteEndpoint : CommandEndpoint<ArchiveNoteCommand>
{
    public override void Configure() { Post("/notes/{noteId}/archive"); AllowAnonymous(); }
}
```

A file that needs `using FastEndpoints;` all the same (a project imports it globally) puts Koto's namespace **after**
the file-scoped namespace: imports inside a namespace win over those of the file, so `ICommand` and
`ICommandHandler<T>` are Koto's there.

```csharp
using FastEndpoints;
namespace Shop.Orders;
using Koto.Application;              // inside the namespace: wins over FastEndpoints.ICommand
```

`Program.cs` keeps `using FastEndpoints;` for `AddFastEndpoints()`; it declares no commands.

## Error code → HTTP status mapping

Status codes come from `KotoApiOptions` (Koto.Api.AspNetCore): exact code → custom rules →
`*.not-found` 404 → `*.already-*` / `*.conflict` 409 → `*.unauthorized` 401 → `*.forbidden` 403 →
`general.*` / `validation.*` 400 → **422** fallback; a field does not change the status. Customize via
`AddKotoApi(o => o.Map("payments.gateway.failed", 502))`.

## Exceptions

Exceptions are for the unexpected: anything a handler throws is a 500 with `general.server.internal-error`, logged
once as an error, details never sent. Two kinds are not faults of the server: a request the client abandoned
(`OperationCanceledException` while `RequestAborted` is cancelled) is recorded as 499 without a body and logged at
Debug, and an exception mapped with `Map<TException>(e => new SomeError(…))` is answered with that error and the
status of its code, logged at Information.

## Several hosts in one test process

FastEndpoints keeps its serializer options and its service resolver in static fields, one per process, and every host
that maps endpoints replaces them. xUnit runs test classes in parallel, so two hosts (`WebApplicationFactory`,
`TestServer`) starting at once can fail with `InvalidOperationException: This JsonSerializerOptions instance is
read-only or has already been used…`, now and then. If more than one test class of an assembly starts a FastEndpoints
host, run the classes one after another:

```csharp
[assembly: CollectionBehavior(DisableTestParallelization = true)]
```

A unit test with FastEndpoints' `Factory.Create` in the same assembly takes services from the last mapped host: after
that host is disposed it throws `ObjectDisposedException`. Keep a host alive for the test, or move such tests to an
assembly that starts no host.

## Upgrading from 0.5.0-preview.11

- A query endpoint answers a GET with an `ETag` and `Cache-Control: private, no-cache`, and `304 Not Modified` without
  a body to a request that names the tag in `If-None-Match` ([A GET is conditional](#a-get-is-conditional)). Nothing to
  change in the code; a client that does not know the headers gets the same `200` as before. Turn it off with
  `[NoConditionalGet]` or `AddKotoApi(o => o.ConditionalGet = false)`. Guide:
  [From 0.5.0-preview.11 to preview.12](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview11-to-preview12).

## Upgrading from 0.5.0-preview.9

- Every command endpoint has `CheckAsync` (before the command) and `AfterAsync` (after it); a command with an outcome
  takes `CommandEndpoint<TCommand, TOutcome, TResult>` with `Answer`. A hand-written `Endpoint<…>` that sent a command
  only to add a step before or after it becomes a Koto endpoint with the step. A `CommandEndpoint<TCommand, TResult>`
  whose `TResult` is an `Outcome` no longer compiles (`KOTO010`).
- Strict binding (see Koto.Api.AspNetCore): optional request properties become nullable; `null` elements of
  `List<string>` and a non-nullable `init` property left `null` are refused. A value from the route or the query string
  is not required in the body.
- A success is the result itself (200) and a void command answers 204; the base endpoints declare `TResult`, not
  `Envelope<TResult>` (code that named `Endpoint<…, Envelope<T>>` changes). Refusals are unchanged. `UseKotoApi()` also
  answers 401/403/404/405/415/429 with the envelope.
- A field-bound domain refusal answers 422, not 400: the status comes from the code alone.
- A value of the wrong type (body, route, query string) is `general.request.malformed` with `field` (it was
  `validation.binding.failed`); a document that is not JSON and a `null` body are `general.request.malformed` without a
  field. A GET is checked by strict binding too, and a GET (or a command with nothing in the body) with
  `Content-Type: application/json` and no body reads the route and the query string instead of answering 400.
- `KotoFastEndpointsConfig.ApplyKotoDefaults` is gone: a configurator assigned in `UseKotoFastEndpoints(c => …)` /
  `MapKotoFastEndpoints(c => …)` runs after Koto's own. Delete the call.
- `GlobalExceptionHandler` and `Koto.Api.FastEndpoints.Middleware.CorrelationContext` / `ICorrelationIdAccessor` are
  gone: `UseKotoApi()` answers exceptions, correlation is `Koto.Application.CorrelationContext.Current`.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 replaces `app.UseFastEndpoints()` with `app.UseKotoFastEndpoints()`, seals `HandleAsync` on every base endpoint (`SendCommandAsync` / `SendQueryAsync` are gone — endpoints implement `Configure()` only) and sends every refusal as the `Envelope<T>` (a success stays the bare result). The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
