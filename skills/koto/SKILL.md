---
name: koto
description: |
  Use when building or extending .NET services with the Koto.* NuGet packages
  (arigatory on nuget.org): scaffolding a new Koto microservice, adding an
  aggregate / value object / command / query / endpoint to a Koto service,
  defining or returning errors (Error catalog, Result, AppResult, EnrichedError,
  Envelope), writing domain or handler tests with Koto.Testing, reading Koto API
  responses in a client, migrating a service from Koto 0.4 to 0.5, choosing Koto
  packages, embedding the koto-agent React chat widget, releasing Koto itself, or
  when the user mentions "Koto" or DDD/CQRS in a project that references
  Koto.Domain or Koto.Application.
metadata:
  skill-version: "0.5.1"
  koto-version: "0.5.0-preview.8"
---

# Koto — building blocks for .NET services whose domain reads like the specification

Koto is a suite of 14 NuGet packages (MIT, `net10.0`) by arigatory: aggregates, value objects, results instead of exceptions, CQRS handlers, EF Core/Marten persistence, Wolverine/Kafka messaging, FastEndpoints + ASP.NET Core API layers.

**Version line: 0.5.0-preview.8.** Install with `--prerelease` (`dotnet add package Koto.Domain --prerelease`) and keep every Koto package on the same version. Pre-1.0: minor and preview bumps carry breaking changes — read `docs/migrations/0.4-to-0.5.md` in the Koto repo before upgrading. This skill describes **0.5.0-preview.8**.

Sources of truth, in priority order:
1. The sample service `samples/Shop` in the Koto repo (github.com/arigatory/Koto) — compiled and tested on every commit. When in doubt, write it the way the sample does.
2. Per-package READMEs — `src/<Package>/README.md` in the repo, the same text as each nuget.org package page.
3. This skill — conventions and the shape of the wiring. **For a signature not shown here, read the package README; never guess from memory of MediatR, ErrorOr or FluentResults.** Namespaces are in [references/dotnet-service.md](references/dotnet-service.md).

## Decision tree

| Task | Read |
|---|---|
| Write or review domain code: aggregate, value object, rule, error, event, their tests | [references/domain-as-spec.md](references/domain-as-spec.md) |
| New .NET service from scratch; add a command / query / endpoint; wiring; namespaces | [references/dotnet-service.md](references/dotnet-service.md) |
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

## Conventions

These are the places where code written from memory of other libraries goes wrong. Follow them exactly.

1. **Always-valid domain.** A value object or an aggregate has a private constructor and a static factory that can refuse: `Email.Create(string) → Result<Email>`, `Order.Place(...) → Result<Order>`. An invalid object cannot be constructed. A factory parses what it is given and never answers "required": there is no `EmailIsRequired`. The validator says what the request needs: `RuleFor(x => x.Email).MustBeValueObject(Email.Create)` — required (a missing one is `general.value.is-required`); `RuleFor(x => x.Phone).MustBeValueObjectOrNull(Phone.Create)` — optional: absent is fine, present must be valid. Something that is not a value object (a list of lines) is required with `RuleFor(x => x.Lines).MustBePresent()` — same code. A nullable type alone does not make a value optional; the rule's name says it.
2. **A refusal is a value, never an exception.** A domain operation returns `Result<T>`, or `Result` when it has no value to return. Fail by returning an error record (`return new OrderAlreadyCancelled(Id);`), succeed by returning the value or `Result.Ok`. There is no `Unit`: `Result<Unit>` and `Unit.Value` do not compile.
3. **Use the result you were given.** `order.Cancel(reason, now)` returns a `Result`; return it or check `IsFailure`. A call whose result is dropped hides the refusal, so it does not compile (`KOTO001`); `_ = order.Cancel(reason, now);` drops it on purpose.
4. **Pass every error on.** `if (x.IsFailure) return x.Errors;` — `Errors` is all of them. `FirstError` is the headline for a log line or a test; returning it drops the rest and does not compile (`KOTO002`). Collect from several sources with `Result.Combine(a, b)`, from a collection with `Result.Traverse(items, Item.Create)`.
5. **Errors are types.** `Error` is abstract — `new Error("…", "…")` does not compile. Each error is a `sealed record X(...) : Error("context.entity.problem", "Message.")`, defined in the layer that detects it (domain rule → domain; "not found" → application). The code has at least three kebab-case segments, validated on construction. The record's properties are sent to the client as `details`. The HTTP status follows from the code: end it with `.not-found` for 404, put `.already-` in it for 409 (`shop.order.already-cancelled`); `shop.order-not-found` is **not** a 404.
6. **Handlers return `AppResult`.** `ICommandHandler<TCommand>` → `Task<AppResult> HandleAsync(TCommand command, CancellationToken ct = default)`; `ICommandHandler<TCommand, TResult>` and `IQueryHandler<TQuery, TResult>` → `Task<AppResult<TResult>>`. `TResult` is the bare type (`ICommand<Guid>`, never `ICommand<Result<Guid>>`). The method is `HandleAsync`, not `Handle`. Success: `return dto;` or `return AppResult.Ok;`.
7. **A domain outcome is the handler's answer as it is.** An error record, `x.Errors` and a whole `Result` / `Result<T>` convert implicitly into `AppResult`: `return new OrderNotFound(id);`, `return placed.Errors;`, `return order.Cancel(reason, now);`. Add to an error only when the handler knows more than the domain: `.ForField(nameof(command.Email))` (which request field), `.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alt.Id))` (a fuller typed error). There is no `.Enrich()` without arguments.
8. **The dispatcher is `ICqrsDispatcher`** (`SendAsync` / `QueryAsync`, both return `AppResult`). No `ISender`, no MediatR (v13+ is commercial).
9. **Strongly-typed IDs** are records: `public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value) { public static OrderId New() => new(Guid.NewGuid()); }`. Use them inside the domain and in error records. At the edge of a use case — command and query properties, the result of a command — use the raw value (`Guid`): `ICommand<Guid>`, `return order.Id.Value;`. A typed id as a command result would be sent as `{ "value": … }`.
10. **Time is a parameter.** A domain method that depends on time takes `DateTimeOffset now`; the handler gets it from an injected `TimeProvider` (`clock.GetUtcNow()`). No `DateTime.UtcNow` in the domain.
11. **Repositories are application ports.** `IOrderRepository : IRepository<Order, OrderId>` lives in the application project. `GetByIdAsync` returns `Task<TAgg?>` (null when missing — not a `Result`); `Add` / `Delete` are synchronous; the commit belongs to `IUnitOfWork` / `TransactionBehavior`. The domain project references `Koto.Domain` only.
12. **Two kinds of aggregate, both in Koto.Domain.** `AggregateRoot<TId>` keeps state and records events with `AddDomainEvent(...)`. `EventSourcedAggregateRoot<TId>` changes state only through `RaiseEvent(...)` + `Apply(IDomainEvent)`. An event-sourced domain project still references `Koto.Domain` only; `Koto.EventSourcing.Marten` is infrastructure.
13. **Pipeline behaviors are opt-in**, in the order written: `AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm)` + `AddKotoValidation(asm)`. Nothing commits automatically without `AddTransactionBehavior()`, and it needs a registered `IUnitOfWork`. A wiring mistake stops the application at start: a command without a handler (or with two), a result wrapper as `TResult`, transactions without a unit of work.
14. **Validators call the domain.** `class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>` — keyed by the **command** type, not by an HTTP request DTO (a validator for any other type never runs). `RuleFor(c => c.Email).MustBeValueObject(Email.Create)`; the error is bound to the field by the library. Do not repeat a domain limit as a number in a validator.
15. **API wiring:** `AddKotoApi()` + `AddFastEndpoints()`, then `app.UseKotoApi()` + `app.UseKotoFastEndpoints()`. Endpoints derive from `CommandEndpoint<TCommand[, TResult]>` / `QueryEndpoint<TQuery, TResult>` / `MappedCommandEndpoint` / `MappedQueryEndpoint` (namespace `Koto.Api.FastEndpoints.Endpoints`) and implement only `Configure()`. Every response is the envelope `{ success, result, errors: [{ code, message, field, details }], correlationId, timestamp }`. Minimal API / MVC: `AddKotoAspNetCore()` and `dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(ctx)` / `.ToActionResultAsync(this)`. A command/query **without properties** is a valid request model (`record GetHealthQuery : IQuery<HealthDto>;` + `QueryEndpoint<GetHealthQuery, HealthDto>`; a parameterless `POST` needs no body, and since 0.5.0-preview.8 neither does a command bound entirely from the route: `Post("/signals/{signalId}/approve")` + `record ApproveSignalCommand(Guid SignalId) : ICommand`) — do not add a dummy property or send `{}`; a host that assigns `Config.Endpoints.Configurator` must call `KotoFastEndpointsConfig.ApplyKotoDefaults(ep)` inside it.
16. **`AddKotoEFCore<TContext>` wires the Wolverine outbox and requires Wolverine.** Without Wolverine and without domain events (since 0.5.0-preview.8): `AddKotoEFCoreWithoutOutbox<TContext>(o => o.UseNpgsql(conn))` — context, `IRepository<,>` and `EfCoreUnitOfWork<TContext>` in one call. Without Wolverine but with events dispatched your own way: plain `AddDbContext<TContext>` (context derives from `KotoDbContext`), hand-written repositories and your own `IUnitOfWork`. `EfCoreUnitOfWork.CommitAsync` throws when aggregates raised events and no outbox exists — events are never dropped silently.
17. **Events:** `IDomainEvent` stays inside the service; `IIntegrationEvent` / `IIntegrationCommand` are versioned public contracts.
18. **Tests name the rule.** `result.Should().BeFailureWith<OrderAlreadyCancelled>().Which.OrderId…`, `order.Should().HaveRaised<OrderCancelledDomainEvent>()`, `order.Should().HaveRaisedNothing()`; an event-sourced aggregate starts from `Given.History<Account>(events…)`. There is no `AggregateTestFixture`. Every service has these one-line tests: `Layers.DomainShouldBePure(typeof(Order).Assembly)`, `Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure)`, `ErrorCatalog.ShouldBeValid(assemblies)`, `DomainMap.ShouldBeUpToDate("../docs/domain-map.md", assemblies)`.
19. **Kafka (`Koto.Messaging.Wolverine`):** `UseKotoKafka` requires an explicit consumer group. Contracts are raw JSON. **Throw** from a consumer to retry; a silent `return` on a missing prerequisite loses data.
20. **Calling another service:** derive from `ServiceHttpClient` (`Koto.Infrastructure.Http`); `ReadResultAsync<T>(response, ct)` → `Result<T>`, `ReadResultAsync(response, ct)` → `Result` when no value is expected; remote failures arrive as `RemoteError`s.
21. **Clients** branch on `success`, then act on `errors[].code` and `errors[].details`, and show `errors[].message` at the input named by `errors[].field`. The HTTP status is a coarse class, not the signal.
22. **License traps:** never add MediatR v13+, MassTransit v9+, FluentAssertions v8+. Use Wolverine, Marten, AwesomeAssertions. FluentValidation v12 is fine (`[12.0.0,13.0.0)`).
