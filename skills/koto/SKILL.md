---
name: koto
description: |
  Use when building or extending .NET services with the Koto.* NuGet packages
  (arigatory on nuget.org): scaffolding a new Koto microservice or worker, adding an
  aggregate / value object / command / query / endpoint / event handler to a Koto
  service, defining or returning errors (Error catalog, Result, AppResult,
  EnrichedError, Envelope), reacting to domain events, publishing or consuming
  integration events (outbox, Kafka, in-process), keeping a read model for a query (a GET answered with one
  read, ETag and 304), calling another service, writing domain, handler or scenario
  tests with Koto.Testing, reading Koto API responses in a client, migrating a
  service from Koto 0.4 or an earlier 0.5 preview, choosing Koto packages, embedding
  the koto-agent React chat widget, releasing Koto itself, or when the user mentions
  "Koto" or DDD/CQRS in a project that references Koto.Domain or Koto.Application.
metadata:
  skill-version: "0.7.0"
  koto-version: "0.5.0-preview.12"
---

# Koto — building blocks for .NET services whose domain reads like the specification

Koto is a suite of 14 NuGet packages (MIT, `net10.0`) by arigatory: aggregates, value objects, results instead of exceptions, CQRS handlers, EF Core/Marten persistence with a transactional outbox, Wolverine/Kafka messaging, FastEndpoints + ASP.NET Core API layers, test helpers that read behaviour from the code.

**Version line: 0.5.0-preview.12.** Install with `--prerelease` and keep every Koto package on the same version. Pre-1.0: preview bumps break things — read `docs/migrations/0.4-to-0.5.md` in the Koto repo before upgrading.

Sources of truth, in priority order:
1. `samples/Shop` (a service) and `samples/Bonus` (a worker: a saga with a partner, a transfer) in the Koto repo (github.com/arigatory/Koto) — compiled and tested on every commit. When in doubt, write it the way the sample does.
2. Package READMEs (`src/<Package>/README.md`, the same text as the nuget.org page). **For a signature not shown here, read the README; never guess from memory of MediatR, ErrorOr or FluentResults.**
3. This skill — conventions and the shape of the wiring.

## Decision tree

| Task | Read |
|---|---|
| Domain code: aggregate, value object, rule, error, event, a rule over two aggregates, their tests | [references/domain-as-spec.md](references/domain-as-spec.md) |
| New service or worker; command / query / endpoint, steps around it; wiring; events, Kafka; calling another service; namespaces | [references/dotnet-service.md](references/dotnet-service.md) |
| A GET that must answer at once: a read model kept in the command's transaction, `ETag` and 304 | [references/dotnet-service.md](references/dotnet-service.md#a-read-model-a-get-answered-with-one-read) |
| Need to refuse the client and still save a change; a command needs to call another system and record the result | [references/sagas-and-outcomes.md](references/sagas-and-outcomes.md) |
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

Do not memorise these: build, start, run the tests, do what the message says.

| Rule | Mechanism |
|---|---|
| A result is used, not dropped | `KOTO001` (`_ = …` drops on purpose) |
| All errors are passed on, not `FirstError` | `KOTO002` |
| Error code `context.entity.problem`, ≥3 kebab-case segments | `KOTO003` |
| "Not found" is `….not-found` | `KOTO004` (warning) |
| `.Value` only after a check the compiler follows; never `#pragma` | `KOTO005` (not in test projects) |
| A command never sends a command | `KOTO006` + `NestedCommandException` |
| No HTTP call and no second connection inside a command | `KOTO007` / `KOTO008` (warnings); at run time Warning 1110 (`AddKotoObservability`) |
| Only `TransactionBehavior` commits: no `IUnitOfWork.CommitAsync`, no Marten `session.SaveChangesAsync()` in a handler | exception |
| An endpoint's `Answer` names every concrete outcome; an outcome is never the body | `KOTO009` / `KOTO010` |
| Presence of request values (body, route, query string, header): `T` required, `T?` optional (a value-type property outside the constructor: mark it `required`) | strict binding → 400 `general.value.is-required` with `field` |
| A body that cannot be read, a value not of its type | `general.request.malformed` |
| Wiring: one handler per command/query with a bare non-nullable result, its dependencies registered, behaviors in order Logging → Validation → Transaction, validators only for commands/queries with `AddValidationBehavior()`, `IUnitOfWork` ⇒ `AddTransactionBehavior()` | start-up checks |
| Every domain event has an `IDomainEventHandler<T>` of its own type or `[NoHandler]` | start-up check |
| An event that other events derive from has no handler of its own (make it `abstract`); a query handler takes no `IUnitOfWork` | start-up check |
| A read model is refreshed once per commit, one command at a time per key; its projection changes no aggregate and asks for no refresh | the commit; exception |
| A projection that is asked for is registered; a query handler takes no `IReadModels` | exception where it is asked for; start-up check |
| A GET of a query carries an `ETag` and answers 304 to a client that has it | `QueryEndpoint`, `ToHttpResult`, `ToActionResult` (off: `[NoConditionalGet]`) |
| Every integration event has a consumer in the service or a Kafka topic | start-up check; the commit throws on one without a route |
| A Wolverine handler takes no storage — it sends a command | start-up check, an early hint; a save of a `KotoDbContext` or a Marten session in the handler throws |
| A Wolverine handler can be built | `services.CompileWolverineHandlersOnStart()` in the test host |
| `LockAsync` once, first, inside a command | exception |
| A durable idempotency store when the service has consumers, outside `Development` | start-up check |
| Partitions of created Kafka topics | required `partitions` of `UseKotoKafka` |
| Parallel writes to one aggregate | concurrency token + repeat → 409 `general.aggregate.conflict` |
| A part of an aggregate loads with the root; no save that drops domain events | EF model check; exception |
| Pure domain, no clock, every error named by a test, fuller errors built, no result shaped like the envelope, current domain map | eight one-line tests ([list](references/domain-as-spec.md#tests-the-rules-as-sentences)) |

Outside the generic host the start-up checks run on `provider.ValidateKoto()` or at the first dispatch.

## Conventions

Where code written from memory of other libraries goes wrong.

1. **Always-valid domain.** Private constructor + static factory that can refuse (`Email.Create(string) → Result<Email>`). A factory parses and never says "required".
2. **A refusal is a value:** `Result<T>` or `Result` (ends `return Result.Ok;`). No `Unit`, no exceptions for rules.
3. **Pass every error on:** `return x.Errors;`; collect with `Result.Combine(a, b)`, `Result.Traverse(items, Item.Create)`.
4. **Errors are types:** `sealed record X(...) : Error("context.entity.problem", "Message.")` in the layer that detects it; properties are `details`, the status follows from the code. No shared "not found".
5. **Handlers return `AppResult` / `AppResult<T>`** (bare, non-nullable): `return new OrderNotFound(id);`, `return order.Cancel(reason, now);`; add only what the handler knows (`.ForField(nameof(command.Email))`, `.Enrich<MeetupFull>(…)`). Refuse and still save a change: [sagas-and-outcomes.md](references/sagas-and-outcomes.md).
6. **The dispatcher is `ICqrsDispatcher`** (`SendAsync` / `QueryAsync`, one scope per command). No MediatR.
7. **Strongly-typed IDs** (`sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)`, write `New()` yourself) inside the domain; raw `Guid` in commands and results.
8. **Time is a parameter:** `DateTimeOffset now` from `TimeProvider` in the handler; a domain event has no clock; an integration event sets `OccurredAt`.
9. **Repositories are application ports** (`IRepository<Order, OrderId>`): `Add`/`Delete` sync, `GetByIdAsync` → `TAgg?`.
10. **One command, one transaction, one changed aggregate.** A second one: read it as an argument, or change it in an `IDomainEventHandler<TEvent>` — [the rules](references/domain-as-spec.md#a-rule-over-two-aggregates). A sequence of commands is the caller's. A command that writes nothing is a query (`IQuery<T>`; a `QueryEndpoint` may `Post`).
11. **A value the handler needs, the handler parses** and binds: `return email.Errors.ForField(nameof(command.Email));`. A validator is for what never reaches the domain.
12. **A command may run more than once** (a lost write race repeats it): an HTTP write or a message must be safe to repeat — a key from the operation, never `Guid.NewGuid()` per attempt. The transaction holds a pooled connection, so call other systems before or after the command, never inside; when the result must be recorded, it is a saga: [references/sagas-and-outcomes.md](references/sagas-and-outcomes.md). A short computation without network (a password hash) may stay inside.
13. **One road.** Only the Koto unit of work commits. A domain event stays in the service; an integration event (versioned) leaves with the commit and needs a consumer or a Kafka topic — also work after the commit (a letter). Wolverine handlers and consumers send a command and never touch storage: a save there throws and writes nothing, also behind a factory the start-up check does not follow — move the write into a command. Not caught behind a factory: another `DbContext`, raw SQL, a write in a constructor or in unawaited work (the table: Koto.Messaging.Wolverine README).
14. **Tests name the rule:** `BeFailureWith<T>().Which…`, `HaveRaised<T>()`; stories: `Scenario`; load: `Concurrently.SendAsync`. Read and commit the diff of `docs/domain-map.md`.
15. **Clients** read a 2xx body as the result (204: none), the envelope on 4xx/5xx: `errors[].code`, `details`, `message` at `field`; a 304 to a GET means the answer they keep is current.
16. **A read model is asked for, not written in place.** A domain event handler calls `readModels.Refresh<TProjection, TKey>(key)`; the `IReadModelProjection<TKey>` rebuilds the rows once per commit, in the command's transaction. Never update a read table inside the handler of each event.
17. **License traps:** never MediatR v13+, MassTransit v9+, FluentAssertions v8+. FluentValidation v12 is fine.
