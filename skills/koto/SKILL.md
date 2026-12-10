---
name: koto
description: |
  Use when building or extending .NET services with the Koto.* NuGet packages
  (arigatory on nuget.org): scaffolding a new Koto microservice or worker, adding an
  aggregate / value object / command / query / endpoint / event handler to a Koto
  service, defining or returning errors (Error catalog, Result, AppResult,
  EnrichedError, Envelope), publishing or consuming events (outbox, translators,
  Kafka, in-process), calling another service, writing domain, handler or scenario
  tests with Koto.Testing, reading Koto API responses in a client, migrating a
  service from Koto 0.4 or an earlier 0.5 preview, choosing Koto packages, embedding
  the koto-agent React chat widget, releasing Koto itself, or when the user mentions
  "Koto" or DDD/CQRS in a project that references Koto.Domain or Koto.Application.
metadata:
  skill-version: "0.6.0"
  koto-version: "0.5.0-preview.10"
---

# Koto — building blocks for .NET services whose domain reads like the specification

Koto is a suite of 14 NuGet packages (MIT, `net10.0`) by arigatory: aggregates, value objects, results instead of exceptions, CQRS handlers, EF Core/Marten persistence with a transactional outbox, Wolverine/Kafka messaging, FastEndpoints + ASP.NET Core API layers, test helpers that read behaviour from the code.

**Version line: 0.5.0-preview.10.** Install with `--prerelease` (`dotnet add package Koto.Domain --prerelease`) and keep every Koto package on the same version. Pre-1.0: minor and preview bumps carry breaking changes — read `docs/migrations/0.4-to-0.5.md` in the Koto repo before upgrading. This skill describes **0.5.0-preview.10**.

Sources of truth, in priority order:
1. The sample service `samples/Shop` in the Koto repo (github.com/arigatory/Koto) — compiled and tested on every commit. When in doubt, write it the way the sample does.
2. Per-package READMEs — `src/<Package>/README.md` in the repo, the same text as each nuget.org package page.
3. This skill — conventions and the shape of the wiring. **For a signature not shown here, read the package README; never guess from memory of MediatR, ErrorOr or FluentResults.** Namespaces are in [references/dotnet-service.md](references/dotnet-service.md).

## Decision tree

| Task | Read |
|---|---|
| Write or review domain code: aggregate, value object, rule, error, event, a rule over two aggregates, their tests | [references/domain-as-spec.md](references/domain-as-spec.md) |
| New service or worker from scratch; command / query / endpoint; wiring; events, Kafka, outbox; calling another service; concurrency; namespaces | [references/dotnet-service.md](references/dotnet-service.md) |
| Fail from a handler, add a field or data to an error, map an error to HTTP, read errors in a client | [references/error-model.md](references/error-model.md) |
| Upgrade a service from Koto 0.4 or from an earlier 0.5 preview | [references/error-model.md](references/error-model.md) (Migration) |
| Embed the koto-agent AI chat widget in a React app | [references/widget.md](references/widget.md) |
| Change Koto itself: spec → ADR → tests → README → skill | [references/workflow.md](references/workflow.md) |
| Release Koto packages to nuget.org (maintainers) | [references/publishing.md](references/publishing.md) |

## The shape of Koto code

```csharp
// Domain — a rule is one line: a condition and the error it returns.
public Result Cancel(string reason, DateTimeOffset now)
{
    if (IsCancelled) return new OrderAlreadyCancelled(Id);
    if (now > CancellableUntil) return new CancellationWindowClosed(CancellableUntil);

    IsCancelled = true;
    AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
    return Result.Ok;
}

// Domain — an error is a record with a stable code; its properties are its data.
public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("shop.order.already-cancelled", "The order is already cancelled.");

// Application — a use case: load, ask the aggregate, return what it said.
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

// Test — the rule is named by its error type.
order.Cancel("Again", now).Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId.Should().Be(order.Id);
```

## What the build and the start already check

Do not spend effort remembering these; write the code, build, start, and do what the message says.

| Rule | Mechanism |
|---|---|
| A result is used, not dropped (also `x?.Op()`, `.ConfigureAwait`, a variable never read) | `KOTO001` compile error; `_ = …` drops on purpose |
| All errors are passed on, never only `FirstError` | `KOTO002` compile error |
| An error code is `context.entity.problem`, ≥3 kebab-case segments | `KOTO003` compile error, with the code to write |
| "Not found" is spelled `….not-found` (else it answers 422) | `KOTO004` warning |
| `.Value` only after a check | `KOTO005` compile error (test projects excluded) |
| A non-nullable request property is present | strict JSON binding → 400 `general.value.is-required` with `field` |
| Every command/query has one handler, a bare result type, a non-nullable query result | start-up check (`AddKotoApplication`) |
| Handlers' and behaviors' dependencies are registered | start-up check; `TimeProvider.System` is registered by `AddKotoApplication` |
| A validator is for a command or query; validators run only with `AddValidationBehavior()` | start-up check (`Koto.Validation`) |
| A registered `IUnitOfWork` has `AddTransactionBehavior()` (or `WithoutTransactions()`) | start-up check |
| Every domain event has a handler or `[NotPublished]`; no Wolverine domain event scraping | start-up check (`UseKotoDurableOutbox`) |
| A durable idempotency store outside `Development` | start-up check (`AddKotoWolverine`) |
| Partitions of created Kafka topics | required `partitions` parameter of `UseKotoKafka` |
| Parallel writes to one aggregate | concurrency token by default + command repeat → `general.aggregate.conflict` (409) |
| A part of an aggregate loads with the root | EF model check (`AutoInclude` / owned) |
| No `SaveChangesAsync` that would drop domain events | exception from `KotoDbContext` |
| The domain reads no clock, every error is named by a test, fuller errors are always built | one-line tests (convention 18) |

Outside the generic host (console, test with a bare `ServiceCollection`) the start-up checks run on `provider.ValidateKoto()` or at the first dispatch.

## Conventions

These are the places where code written from memory of other libraries goes wrong. Follow them exactly.

1. **Always-valid domain.** A value object or an aggregate has a private constructor and a static factory that can refuse: `Email.Create(string) → Result<Email>`, `Order.Place(...) → Result<Order>`. A factory parses and never answers "required" (no `EmailIsRequired`). The validator says what the request needs: `RuleFor(x => x.Email).MustBeValueObject(Email.Create)` — required; `MustBeValueObjectOrNull(Phone.Create)` — optional, valid when present; `MustBePresent()` — for what is not a value object and the type cannot express.
2. **A refusal is a value, never an exception.** A domain operation returns `Result<T>`, or `Result` when it has no value. Fail by returning an error record, succeed by returning the value or `Result.Ok`. There is no `Unit`.
3. **Use the result you were given** — return it, or `if (x.IsFailure) return x.Errors;` and then read `x.Value`.
4. **Pass every error on** with `x.Errors`; `FirstError` is a headline for logs and tests. Collect with `Result.Combine(a, b)`, `Result.Traverse(items, Item.Create)`.
5. **Errors are types.** `Error` is abstract; each error is a `sealed record X(...) : Error("context.entity.problem", "Message.")` in the layer that detects it (domain rule → domain; "not found" → application). The record's properties are `details` on the wire. The status follows from the code: `….not-found` 404, `.already-` 409, `general.*` / field-bound 400, otherwise 422. There is no shared "not found" error — write `OrderNotFound`.
6. **Handlers return `AppResult`.** `ICommandHandler<TCommand>` → `Task<AppResult> HandleAsync(TCommand command, CancellationToken ct = default)`; `ICommandHandler<TCommand, TResult>` / `IQueryHandler<TQuery, TResult>` → `Task<AppResult<TResult>>`. `TResult` is the bare, non-nullable type.
7. **A domain outcome is the handler's answer as it is:** `return new OrderNotFound(id);`, `return placed.Errors;`, `return order.Cancel(reason, now);`. Add only what the handler knows: `.ForField(nameof(command.Email))`, `.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alt.Id))`.
8. **The dispatcher is `ICqrsDispatcher`** (`SendAsync` / `QueryAsync`, scoped — one scope per command outside HTTP). No MediatR.
9. **Strongly-typed IDs** are records: `public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value) { public static OrderId New() => new(Guid.NewGuid()); }`. Inside the domain and in errors; at the edge of a use case (command properties, results) the raw `Guid`. `Guid.NewGuid()` in the domain only inside an id type.
10. **Time is a parameter.** A domain method takes `DateTimeOffset now`; the handler takes it from `TimeProvider`. Events too: a domain event has no time of its own — when the moment matters it is a property filled from `now` (`OrderCancelled(OrderId, string Reason, DateTimeOffset CancelledAt)`). An integration event gets `{ OccurredAt = clock.GetUtcNow() }` (required).
11. **Repositories are application ports.** `IOrderRepository : IRepository<Order, OrderId>` in the application project; `GetByIdAsync` → `Task<TAgg?>`; `Add` / `Delete` synchronous; the commit belongs to `TransactionBehavior`. Writes go through aggregates only — never `SaveChangesAsync` or raw SQL in a handler.
12. **One command changes one aggregate.** A rule over two aggregates: the changed one gets the other as a read-only argument (`meetup.Join(member, now)`), or a domain service decides from both and the changed one takes the decision. A second aggregate that must change reacts to a domain event. Do not improvise anything else — recipe in [domain-as-spec.md](references/domain-as-spec.md#a-rule-over-two-aggregates).
13. **Pipeline, in the order written:** `AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm)` + `AddKotoValidation(asm)` (registers validators only).
14. **A command may run more than once.** On a write conflict `TransactionBehavior` repeats the whole command in a new scope (`AddTransactionBehavior(maxAttempts: 3)`), then answers `general.aggregate.conflict`. Nothing to configure, nothing to catch; but anything the handler does outside the database (an HTTP call, a message) must be safe to repeat: a key derived from the operation, never `Guid.NewGuid()` per attempt.
15. **API wiring:** `AddKotoApi()` + `AddFastEndpoints()`, then `app.UseKotoApi()` + `app.UseKotoFastEndpoints()`. Endpoints derive from `CommandEndpoint<…>` / `QueryEndpoint<…>` / `Mapped*Endpoint<…>` and implement only `Configure()`. A property that may be absent is nullable in the command — the type is the rule of presence. Minimal API / MVC: `AddKotoAspNetCore()` + `app.UseKotoExceptionHandler()`, `dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(ctx)`. An exception a client can act on: `Map<TException>(e => error)`.
16. **Persistence:** `AddKotoEFCore<TContext>` (context derives from `KotoDbContext`) registers repositories, the unit of work and the Wolverine outbox — it needs Wolverine. A part of an aggregate is owned or `AutoInclude`d; another aggregate is referenced by id. `HasNoConcurrencyCheck()` only where the last writer should win on purpose. Without Wolverine and without events: `AddKotoEFCoreWithoutOutbox<TContext>`. Event sourcing: `AddKotoMarten` (with Wolverine) or `AddKotoMartenWithoutOutbox`.
17. **Events leave through the outbox only.** `IDomainEvent` stays in the service; `IIntegrationEvent` / `IIntegrationCommand` are versioned contracts. A domain event that should leave becomes an integration event in a `DomainEventTranslator<TDomain, TIntegration>`; an integration event from a command goes through `IIntegrationEventPublisher` and leaves with the commit. A domain event nobody handles is `[NotPublished]`. In-process subscribers: `UseKotoInProcessMessaging(asm)`; Kafka: `UseKotoKafka(kafka, group, partitions, asm)`; consumers derive from `IntegrationEventConsumerBase<T>` (once per consumer and event) and **throw** to retry.
18. **Tests name the rule.** `result.Should().BeFailureWith<OrderAlreadyCancelled>().Which…`, `order.Should().HaveRaised<OrderCancelledDomainEvent>()`, `.Should().BeSuccess().Which` instead of `.Value`. Every service has seven one-line tests: `Layers.DomainShouldBePure`, `Layers.ShouldNotReference(…, Layers.Infrastructure)`, `Layers.DomainShouldNotReadTheClock`, `ErrorCatalog.ShouldBeValid`, `ErrorCatalog.ShouldBeCovered`, `ErrorCatalog.EnrichmentShouldBeComplete`, `DomainMap.ShouldBeUpToDate`. Rules that interact: a `Scenario`; an invariant under load: `Concurrently.SendAsync`. After a behaviour change read the diff of `docs/domain-map.md` and commit it with the code.
19. **Calling another service:** derive from `ServiceHttpClient`; `ReadResultAsync<T>(Http.GetAsync(…, ct), ct)` — pass the call, so timeouts and refused connections are results too (no `try/catch`). Only safe methods are retried; a write that may be repeated carries `request.WithIdempotencyKey($"order-{orderId}")`.
20. **Clients** branch on `success`, act on `errors[].code` and `details`, show `message` at the input named by `field`. The HTTP status is a coarse class.
21. **License traps:** never add MediatR v13+, MassTransit v9+, FluentAssertions v8+. Use Wolverine, Marten, AwesomeAssertions. FluentValidation v12 is fine (`[12.0.0,13.0.0)`).
