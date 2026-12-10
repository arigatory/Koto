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

**Version line: 0.5.0-preview.10.** Install with `--prerelease` and keep every Koto package on the same version. Pre-1.0: preview bumps break things — read `docs/migrations/0.4-to-0.5.md` in the Koto repo before upgrading.

Sources of truth, in priority order:
1. `samples/Shop` in the Koto repo (github.com/arigatory/Koto) — compiled and tested on every commit. When in doubt, write it the way the sample does.
2. Package READMEs (`src/<Package>/README.md`, the same text as the nuget.org page). **For a signature not shown here, read the README; never guess from memory of MediatR, ErrorOr or FluentResults.**
3. This skill — conventions and the shape of the wiring.

## Decision tree

| Task | Read |
|---|---|
| Domain code: aggregate, value object, rule, error, event, a rule over two aggregates, their tests | [references/domain-as-spec.md](references/domain-as-spec.md) |
| New service or worker; command / query / endpoint; wiring; events, Kafka; calling another service; namespaces | [references/dotnet-service.md](references/dotnet-service.md) |
| Fail from a handler, enrich an error, HTTP status, read errors in a client; upgrade from 0.4 or an earlier preview | [references/error-model.md](references/error-model.md) |
| Embed the koto-agent AI chat widget in a React app | [references/widget.md](references/widget.md) |
| Change Koto itself / release it | [references/workflow.md](references/workflow.md), [references/publishing.md](references/publishing.md) |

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

## What the build, the start and the tests already check

Do not memorise these: write the code, build, start, run the tests, do what the message says.

| Rule | Mechanism |
|---|---|
| A result is used, not dropped | `KOTO001` (`_ = …` drops on purpose) |
| All errors are passed on, not `FirstError` | `KOTO002` |
| Error code `context.entity.problem`, ≥3 kebab-case segments | `KOTO003` |
| "Not found" is `….not-found` | `KOTO004` (warning) |
| `.Value` only after a check (`if`, pattern, `switch`, `Combine`, LINQ `Where(r => r.IsSuccess)`); never `#pragma` | `KOTO005` (not in test projects) |
| Presence of request values: `T` required, `T?` optional (with or without `= null`), no `null` in `List<string>`, `init` properties too | strict binding → 400 `general.value.is-required` with `field` |
| A body that cannot be read | `general.request.malformed` |
| One handler per command/query, bare non-nullable result | start-up check |
| Dependencies of handlers and behaviors registered | start-up check (reads constructors) |
| Behaviors in order Logging → Validation → Transaction, across all `AddKotoApplication` calls | start-up check |
| Validators only for commands/queries, only with `AddValidationBehavior()` | start-up check |
| `IUnitOfWork` registered ⇒ `AddTransactionBehavior()` or `WithoutTransactions()` | start-up check |
| Every domain event of an EF aggregate has a handler or `[NotPublished]`; no Wolverine EF scraping | start-up check |
| A domain event handler that loads aggregates commits | start-up check (`UseKotoInProcessMessaging`) |
| A durable idempotency store when the service has consumers, outside `Development` | start-up check |
| Partitions of created Kafka topics | required `partitions` of `UseKotoKafka` |
| Parallel writes to one aggregate | concurrency token + repeat → 409 `general.aggregate.conflict` |
| A part of an aggregate loads with the root | EF model check |
| No save that would drop domain events | exception from `KotoDbContext` |
| Pure domain, no clock, every error named by a running test, fuller errors always built, events survive the queue, current domain map | eight one-line tests ([list](references/domain-as-spec.md#tests-the-rules-as-sentences)) |

Outside the generic host the start-up checks run on `provider.ValidateKoto()` or at the first dispatch.

## Conventions

The places where code written from memory of other libraries goes wrong.

1. **Always-valid domain.** Value objects and aggregates: private constructor + static factory that can refuse (`Email.Create(string) → Result<Email>`). A factory parses and never says "required".
2. **A refusal is a value.** A domain operation returns `Result<T>`, or `Result` (ends with `return Result.Ok;`). No `Unit`, no exceptions for rules.
3. **Pass every error on:** `if (x.IsFailure) return x.Errors;`. Collect with `Result.Combine(a, b)`, `Result.Traverse(items, Item.Create)`.
4. **Errors are types:** `sealed record X(...) : Error("context.entity.problem", "Message.")` in the layer that detects it ("not found" → application). Properties are `details` on the wire; the status follows from the code. No shared "not found".
5. **Handlers return `AppResult` / `AppResult<T>`** (`TResult` bare, non-nullable). A domain outcome is the answer as it is: `return new OrderNotFound(id);`, `return placed.Errors;`, `return order.Cancel(reason, now);`. Add only what the handler knows: `.ForField(nameof(command.Email))`, `.Enrich<MeetupFull>(…)`.
6. **The dispatcher is `ICqrsDispatcher`** (`SendAsync` / `QueryAsync`, scoped — one scope per command outside HTTP). No MediatR.
7. **Strongly-typed IDs** (`sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)`) inside the domain; raw `Guid` in commands and results.
8. **Time is a parameter:** `DateTimeOffset now`, from `TimeProvider` in the handler. A domain event has no clock: a moment that matters is a property filled from `now`. An integration event sets `OccurredAt = clock.GetUtcNow()`.
9. **Repositories are application ports:** `IOrderRepository : IRepository<Order, OrderId>`; `Add`/`Delete` sync, `GetByIdAsync` → `TAgg?`. Writes go through aggregates; `TransactionBehavior` commits.
10. **One command changes one aggregate.** Reading a second one: a read-only argument or a domain service. Changing a second one: `DomainEventHandler<TEvent>` with a compensation — [recipe](references/domain-as-spec.md#a-rule-over-two-aggregates). Nothing else.
11. **A value the handler needs, the handler parses** and binds the refusal: `if (email.IsFailure) return email.Errors.ForField(nameof(command.Email));`. A validator is for what only the request needs: presence the type cannot express (`MustBePresent()`), an optional value (`MustBeValueObjectOrNull`), `Must(…).WithErrorCode("ctx.entity.problem")`.
12. **A command may run more than once.** The handler runs in one database transaction; a lost write race rolls everything back and repeats it in the same scope. An HTTP write or a message must be safe to repeat (a key from the operation, never `Guid.NewGuid()` per attempt). A slow external call goes before or after the command, or the command is `INonTransactionalCommand`.
13. **Events leave through the outbox only.** `IDomainEvent` stays in the service; `IIntegrationEvent` is a versioned contract. Domain → integration: `DomainEventTranslator<,>`. From a command: `IIntegrationEventPublisher` (leaves with the commit). Consumers derive from `IntegrationEventConsumerBase<T>` and **throw** to retry.
14. **Tests name the rule:** `BeFailureWith<T>().Which…`, `HaveRaised<T>()`, `BeSuccess().Which` instead of `.Value`. Interacting rules: `Scenario`; invariants under load: `Concurrently.SendAsync`. After a behaviour change read the diff of `docs/domain-map.md` and commit it.
15. **Clients** branch on `success`, act on `errors[].code` and `details`, show `message` at `field`. The HTTP status is a coarse class.
16. **License traps:** never MediatR v13+, MassTransit v9+, FluentAssertions v8+. FluentValidation v12 is fine.
