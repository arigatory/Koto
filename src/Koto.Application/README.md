# Koto.Application

CQRS dispatcher, pipeline behaviors, the application-layer error model (`EnrichedError`,
`AppResult<T>`, `Envelope<T>`) and cross-service integration abstractions. Part of the
[Koto](https://github.com/arigatory/Koto) suite.

## Install

```bash
dotnet add package Koto.Application
```

## What's included

| Type | Purpose |
|---|---|
| `ICommand` / `ICommand<TResult>` / `IQuery<TResult>` | Marker interfaces for write and read operations |
| `ICommandHandler<T>` / `ICommandHandler<T, TResult>` / `IQueryHandler<TQuery, TResult>` | Handler contracts: `Task<AppResult>` for a command without a value, `Task<AppResult<TResult>>` otherwise |
| `ICqrsDispatcher` | Dispatches commands and queries through the pipeline |
| `IPipelineBehavior<TRequest, TResponse>` | Middleware for the CQRS pipeline |
| `KotoApplicationOptions` | Opt-in behaviors (`AddLoggingBehavior()`, `AddTransactionBehavior()`, `AddBehavior(type)`), `ValidateHandlers` |
| `LoggingBehavior<,>` / `TransactionBehavior<,>` | Built-in behaviors |
| `IUnitOfWork` / `IRepository<TAgg, TId>` | Persistence ports implemented by infrastructure |
| `AppResult` / `AppResult<T>` | What a handler returns: success (with a value) or an `ErrorList<EnrichedError>`. Domain errors and results convert implicitly |
| `EnrichedError` | A domain `Error` plus request context: `Field` and optional `Details`; keeps the original as `Inner` |
| `ErrorEnrichment` | What a handler can add to an error: `ForField`, `Enrich<TError>`, `WithDetails` |
| `ErrorDetails` | Flattens an error's record properties into wire `details` |
| `Envelope<T>` / `EnvelopeError` | The one response shape for every transport |
| `IIntegrationEvent` / `IntegrationEvent` / `IIntegrationCommand` | Cross-service contracts |
| `IIntegrationEventPublisher` / `IIntegrationCommandDispatcher` | Implemented by `Koto.Messaging.Wolverine` |
| `IntegrationEventTopics` | `Topic` constant convention for integration contracts |
| `PagedList<T>` | Page of results with metadata |
| `KotoApplicationAssemblies` | The scanned assemblies (used by the API layer's error-catalog checks) |

## Register

```csharp
builder.Services.AddKotoApplication(
    o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),  // order = execution order
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);           // scans validators
```

Wiring mistakes stop the application at start, not at the first request:

- a command or query in the scanned assemblies has no handler, or more than one;
- a command or query declares a result wrapper as its result — `ICommand<Result<Guid>>` instead of `ICommand<Guid>`;
- `AddTransactionBehavior()` is enabled and no `IUnitOfWork` is registered.

Set `o.ValidateHandlers = false` if handlers are registered by hand.

## From the domain to the client

| Layer | Returns | Errors |
|---|---|---|
| Domain | `Result` / `Result<T>` | `Error` records from the catalog |
| Application (handlers) | `AppResult` / `AppResult<T>` | `EnrichedError` |
| API | `Envelope<T>` | `EnvelopeError` (flat: `code`, `message`, `field`, `details`) |

A domain outcome is the handler's answer as it is. An `Error`, `x.Errors` or a whole `Result` converts
implicitly into `AppResult`, and every error is kept:

<!-- snippet:koto/handler -->
```csharp
public sealed record CancelOrderCommand(Guid OrderId, string Reason) : ICommand;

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
```
<!-- /snippet -->

A command that returns a value declares it — `ICommand<Guid>` — and its handler returns
`Task<AppResult<Guid>>`. The value converts implicitly too: `return order.Id.Value;`.

### When the handler knows more than the domain

Three verbs add to an error on its way out. Use them only when there is something to add.

```csharp
// which request field was wrong — the client highlights the input
if (await customers.IsRegisteredAsync(email, ct))
    return new EmailAlreadyRegistered(email.Address).ForField(nameof(command.Email));

// every error of a failed result, bound to one field
var lines = Result.Traverse(command.Lines, line => OrderLine.Create(line.Product, line.Quantity));
if (lines.IsFailure) return lines.Errors.ForField(nameof(command.Lines));

// a fuller error with data only the application has
var joined = meetup.Join(user.Id);
if (joined.IsFailure)
    return joined.Errors.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alternative.Id));
```

A fuller error is a record deriving from `EnrichedError` that wraps the domain error and adds its own
properties:

```csharp
public sealed record MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeMeetupId)
    : EnrichedError(Cause);
```

On the wire the chain is flat: `details = { "capacity": 8, "alternativeMeetupId": "…" }`. A
`StronglyTypedId` in an error (`OrderAlreadyCancelled(OrderId OrderId)`) is sent as its value:
`"orderId": "7c9e…"`. `WithDetails(...)` is for optional extras; the record properties are the contract.

Errors found by a validator are bound to their field by the library (see `Koto.Validation`).

Do not return `x.FirstError` — it is one error of several, and the compiler rejects it (`KOTO002`). Return `x.Errors`.

## Envelope — one shape for every transport

```json
{ "success": true,  "result": { "id": "…" }, "errors": [], "correlationId": "0f3c…", "timestamp": "2026-11-08T02:11:03Z" }

{ "success": false, "result": null,
  "errors": [ { "code": "identity.otp.too-many-attempts", "message": "Too many attempts.",
                "field": null, "details": { "retryAfterSeconds": 42 } } ],
  "correlationId": "0f3c…", "timestamp": "2026-11-08T02:11:09Z" }
```

`Envelope<T>` lives here, not in the HTTP package, so a SignalR hub or a Kafka reply can return it too:

```csharp
public async Task<Envelope<ChatReplyDto>> Ask(AskCommand command)          // SignalR hub method
{
    var result = await dispatcher.SendAsync<ChatReplyDto>(command, Context.ConnectionAborted);
    return result.ToEnvelope(timeProvider.GetUtcNow());
}
```

On HTTP every failure is sent as `Envelope<object?>`, so `result` is `null` whatever the result type;
`ToEnvelope<T>` on a typed transport (a hub method returning `Envelope<Guid>`) yields `default(T)` on
failure, so prefer reference DTOs there. `field` is camelCased per path segment to match the JSON the
client sent; `success` is the discriminator clients branch on. HTTP status codes remain meaningful and
are chosen by the API layer (`Koto.Api.AspNetCore`).

## Pipeline behaviors

Behaviors are resolved against the **concrete** command/query type: an open-generic registration
like `ValidationBehavior<,>` closes over `PlaceOrderCommand` at dispatch time, so
`IValidator<PlaceOrderCommand>` is discovered. A behavior can also target a single request by
implementing `IPipelineBehavior<PlaceOrderCommand, AppResult<Guid>>`.

`TransactionBehavior` commits on success and rolls back on a failed `AppResult`; commands marked
`INonTransactionalCommand` manage `IUnitOfWork` themselves.

## Pagination

`PagedList<T>` carries `Items`, `Page`, `PageSize`, `TotalCount`, `TotalPages`, `HasNextPage`,
`HasPreviousPage`. Return it from query handlers (`IQuery<PagedList<OrderDto>>`); materialize from
EF Core with `ToPagedListAsync` in `Koto.Infrastructure.EFCore`.

## Upgrading from 0.4

0.5 changes the handler contract: handlers and `ICqrsDispatcher` return `AppResult` / `AppResult<T>` (no `Unit`), domain errors and results convert into them implicitly, `Error.Field` moved to `EnrichedError`, and `AddKotoApplication` fails at startup when a command has no handler. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).

## Correlation and telemetry

- `CorrelationContext.Current` — the one correlation id of the library: the request's `X-Correlation-ID`
  (Koto.Api.FastEndpoints), the incoming message's id (Koto.Messaging.Wolverine), otherwise the trace id of
  `Activity.Current`. The envelope, the logs (Koto.Observability), outgoing HTTP calls (Koto.Infrastructure.Http) and
  outgoing Kafka messages read it. `ICorrelationIdAccessor` / `CorrelationIdAccessor` — the same value from DI.
- `KotoDiagnostics` — `ActivitySource("Koto")` and `Meter("Koto")`. The dispatcher opens a `koto.command` /
  `koto.query` span per request (display name — the request type; tags `koto.request.type`, `koto.outcome`
  = `success` / `failure` / `exception`, `error.code` = the first error) and counts `koto.requests`,
  `koto.request.duration` and `koto.errors` (by `error.code`).
- `LoggingBehavior` logs start and success at `Debug`, a failed result at `Information` with the first error code,
  an exception at `Error`.
