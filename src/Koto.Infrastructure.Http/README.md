# Koto.Infrastructure.Http

Anti-Corruption Layer for synchronous HTTP calls between services. Part of the [Koto](https://github.com/arigatory/Koto) suite.

## Install

```bash
dotnet add package Koto.Infrastructure.Http
```

## What's included

| Type | Purpose |
|---|---|
| `ServiceHttpClient` | Abstract base for typed HTTP clients; reads the result of a success, the Koto envelope of a refusal, and maps other HTTP errors and transport failures to `Result<T>` |
| `RemoteError` | An error returned by another Koto service (code, message, field, details) |
| `HttpErrors` | Catalog for non-envelope responses and transport failures (`general.resource.not-found`, `general.remote.upstream-unavailable`, …) |
| `IdempotencyKey` | `request.WithIdempotencyKey(key)`: the only way to let a POST/PUT/PATCH/DELETE be retried |
| `CorrelationIdHandler` | Sends the current `CorrelationContext` id (Koto.Application) as `X-Correlation-ID` — no wiring needed |
| `AddServiceHttpClient<TInterface, TImplementation>()` | Registers with standard resilience (retry of safe methods + circuit breaker + timeout) |

## Usage

### 1 — Define the application interface (no HTTP here)

```csharp
// Application layer
public interface IPaymentService
{
    Task<Result<Payment>> GetAsync(PaymentId payment, CancellationToken ct);
    Task<Result<PaymentId>> ChargeAsync(OrderId order, Money amount, CancellationToken ct);
    Task<Result> RefundAsync(PaymentId payment, CancellationToken ct);
}
```

### 2 — Implement with the HTTP client

```csharp
// Infrastructure layer
public class PaymentServiceHttpClient : ServiceHttpClient, IPaymentService
{
    public PaymentServiceHttpClient(HttpClient http) : base(http) { }

    public Task<Result<Payment>> GetAsync(PaymentId payment, CancellationToken ct) =>
        ReadResultAsync<Payment>(Http.GetAsync($"/charges/{payment.Value}", ct), ct);

    public Task<Result<PaymentId>> ChargeAsync(OrderId order, Money amount, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/charges")
        {
            Content = JsonContent.Create(new { amount.Amount, amount.Currency }),
        }.WithIdempotencyKey($"order-{order.Value}");   // safe to retry: the payment service applies it once
        return ReadResultAsync<PaymentId>(Http.SendAsync(request, ct), ct);
    }

    public Task<Result> RefundAsync(PaymentId payment, CancellationToken ct) =>
        // no key: a refused or timed-out refund is reported, never repeated
        ReadResultAsync(Http.PostAsync($"/charges/{payment.Value}/refund", content: null, ct), ct);
}
```

`ReadResultAsync` takes the call in flight (`Http.GetAsync(…)`, not its awaited response), so a failure
to get any answer at all becomes a failed result too.

### 3 — Register

```csharp
// X-Correlation-ID of the current request or message goes out by itself (Koto.Application CorrelationContext).
services.AddServiceHttpClient<IPaymentService, PaymentServiceHttpClient>(
    name: "payment-service",
    baseUrl: config["Services:Payment:BaseUrl"]!);
```

The interface is registered with a factory. A Wolverine consumer may take it in its constructor:
`UseKotoInProcessMessaging` (Koto.Messaging.Wolverine) lets Wolverine resolve it from the container, whichever of the
two the service calls first.

### Resilience

The standard resilience pipeline is applied automatically:

| Setting | Koto default |
|---|---|
| Attempt timeout | 3 s |
| Total timeout (all attempts and delays) | 10 s |
| Retries | 3, from 200 ms with exponential back-off and jitter, on 5xx/408/429, timeouts and connection failures |
| Retried methods | GET, HEAD, OPTIONS, TRACE; POST, PUT, PATCH, DELETE only with an `Idempotency-Key` header |
| Circuit breaker | Microsoft.Extensions.Http.Resilience defaults: opens for 5 s when 10 % of at least 100 attempts within 30 s failed |

While the circuit is open a call fails at once with `general.remote.upstream-unavailable`, without reaching the other
service: in an outage that is expected, and whatever must happen anyway is repeated later by a job over the database.

Every attempt writes a Polly line `Execution attempt` (category `Polly`), at `Information` also for each call the open
circuit rejected, with its stack trace: an outage fills the log with them. To quiet them see [The retry lines of the HTTP
client](https://github.com/arigatory/Koto/blob/main/src/Koto.Observability/README.md#the-retry-lines-of-the-http-client).

A request that changes something is not repeated blindly: the server may have applied it before the
connection broke, and a second POST would charge twice. Give it a key with `WithIdempotencyKey(key)`
when the receiving service deduplicates by `Idempotency-Key`; the same key goes out on every attempt.

Adjust the pipeline per client after Koto's defaults:

```csharp
services.AddServiceHttpClient<IReportService, ReportClient>("reports", baseUrl, o =>
    o.Resilience = r => r.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30));
```

**Mind the command.** The unit of work holds a database transaction while the handler runs (ADR-035), so a
slow dependency inside a command keeps a pooled connection for up to the total timeout: call it before or after
the command (a consumer of the command's integration event calls it and sends the outcome as a command). And `AddTransactionBehavior(maxAttempts)` runs the
whole handler again after a concurrency conflict, and the remote call goes out again with it. A call that changes something
therefore needs an idempotency key derived from the operation (the order id, the payment id), never a
fresh `Guid` per attempt: then the repeat of the command is recognised by the receiving service as well.

### Reading responses

`ReadResultAsync<T>` returns a domain `Result<T>`, `ReadResultAsync` a `Result` for calls that return
no value. The calling handler returns them like any other domain result.

- A **success** status carries the result itself: a Koto service never wraps a success in an envelope (ADR-041), so the
  body is deserialized as `T` — a result with `success` and `errors` properties of its own (an import report, a batch
  check) included. An empty body or `null` where a value is expected is `HttpErrors.ResponseEmpty` (502 to the caller); `ReadResultAsync`
  without a value reads any success as `Result.Ok`.
- A **refusal** with a Koto envelope: each entry of `errors` becomes a
  `RemoteError` (the remote `code`, `message`, `field` and `details`). Domain codes cross the
  service boundary intact, so `if (result.FirstError.Code == "wallet.account.insufficient-funds")`
  works without parsing JSON by hand. A malformed remote code becomes `general.remote.unknown-error`
  with the original code in `details.remoteCode` (502 to the caller: the other service broke the format).
- An envelope whose only error is one of the codes Koto writes for an answer no endpoint gave
  (`general.request.unauthorized`, `general.request.forbidden`, `general.route.not-found`, `general.method.not-allowed`,
  `general.media-type.unsupported`, `general.request.rate-limited`, `general.request.refused`,
  `general.server.internal-error`, `general.server.failed`, `general.server.unavailable`) is mapped by its status, like a body-less answer: a remote 401 means this service is
  misconfigured, so it is our 502, not our 401.
- Any other refusal is mapped by its status through `MapErrorResponse`.
- No answer at all: a failed result, not an exception. Only the cancellation of the caller's own token is thrown.

| Outcome | Error | Caller's API status |
|---|---|---|
| 404 | `HttpErrors.ResourceNotFound` — `general.resource.not-found` | 404 |
| 409 | `HttpErrors.ResourceConflict` — `general.resource.conflict` | 409 |
| 429 | `HttpErrors.RateLimited` — `general.remote.rate-limited` (`details.retryAfterSeconds`) | 429 |
| 503, connection refused, open circuit | `HttpErrors.UpstreamUnavailable` — `general.remote.upstream-unavailable` (`details.statusCode`, null without a response) | 503 |
| 408, 504, resilience timeout | `HttpErrors.UpstreamTimeout` — `general.remote.upstream-timeout` | 504 |
| 400 / 422, other 5xx, any other status | `HttpErrors.UpstreamFailed` — `general.remote.upstream-failed` (`details.statusCode`) | 502 |

The status column is `KotoApiOptions.StatusCodeFor` in Koto.Api.AspNetCore: a failing dependency shows up
as 5xx in your metrics, not as clients' bad requests. A 400/422 without an envelope is a request *this* service
built and the other one refused, so it is a 502 too, and its body (an HTML page, a stack trace) never becomes the
message your clients read. Override `protected override Error MapErrorResponse(HttpResponseMessage response, string? body)` to read a remote format you know and map it
to errors of your own catalog.

## Service-to-service auth

```csharp
// calling side
services.AddServiceHttpClient<IWalletService, WalletClient>(
    "wallet", "http://wallet", o => o.ApiKey = configuration["ServiceAuth:Key"]!);

// receiving side (Koto.Api.AspNetCore)
services.AddAuthentication().AddServiceKey(configuration["ServiceAuth:Key"]!);
// internal endpoint: Roles("Service")
```

## Upgrading from 0.5.0-preview.9

- `ReadResultAsync<T>(response, ct)` → `ReadResultAsync<T>(Http.GetAsync(…, ct), ct)`: transport failures are results.
- POST/PUT/PATCH/DELETE are retried only with `request.WithIdempotencyKey(key)`.
- `HttpErrors.ServerUnexpected` / `HttpFailure` → `UpstreamUnavailable` / `UpstreamTimeout` / `UpstreamFailed` /
  `RateLimited` (`general.remote.*`, 503/504/502/429 to the caller). `HttpErrors.RequestInvalid` is gone: a 400/422
  without a Koto envelope is `UpstreamFailed` (502) and its body stays in the log; override `MapErrorResponse` to read
  a partner's own error format.
- Timeouts: 3 s an attempt, 10 s a call. `ICorrelationIdAccessor` comes from `Koto.Application`; nothing to wire.
- A remote 401/403/unknown route/405/415/429/500 now carries a Koto envelope; it is read by its status as before (502,
  404 `ResourceNotFound`, 429 `RateLimited`), not as the remote's refusal.
- `general.response.empty` and `general.remote.unknown-error` reach the caller's client as 502 (were 400): the other
  service failed, not the client's request.
- A success is never read as an envelope: a result with `success`/`errors` properties is the result. A service still on
  preview.9 wraps its successes; update it together with its callers.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 unwraps the Koto envelope of the remote service into `RemoteError`s that keep the remote code, and moves the fallback errors for non-envelope responses into `HttpErrors` with new codes (`general.conflict` → `general.resource.conflict`, …). The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
