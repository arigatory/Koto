# Koto

Building blocks for .NET services whose domain code reads like the specification.

Koto takes HTTP, transactions, validation and error plumbing off your hands. What is left to write is the
business itself: a rule is one line, an error is a named type, a use case is three statements.

```bash
dotnet add package Koto.Domain --prerelease
```

---

## Why

Software is hard because the business is complicated — not because of HTTP, transactions or JSON. Yet in most
services the code is mostly about the second kind: status codes, `try` and `catch`, mapping, wiring.

Koto is a set of small NuGet packages over free .NET libraries: EF Core, Wolverine, Marten, FastEndpoints.
They carry the technical complexity, so the code you write and read stays about orders, customers and money.
Take the packages you need. Everything underneath is free and stays free: no MediatR v13+, MassTransit v9+ or
FluentAssertions v8+.

## Three requirements, and all the code that carries them out

Take an online shop and three things its owner asked for:

> 1. A customer registers with an email address. Addresses on the shop's own domain belong to staff: nobody
>    becomes a customer with one of those.
> 2. An order can be cancelled within 30 minutes of placing it, and only once.
> 3. When a cancellation is refused, the customer must learn why.

Below is all the code it takes: six small pieces, copied by a script from [`samples/Shop`](samples/), a service
that compiles and is tested on every commit. Under each piece is the same thing written without Koto.

### 1. An email is a type, not a string

While an email is a `string`, it gets checked wherever someone remembered to, and the knowledge of which
addresses belong to staff is copied from file to file. Make it a type: the check lives in one place, the
knowledge lives next to the data.

<!-- snippet:koto/value-object -->
```csharp
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    private Email(string address) => Address = address;

    public string Address { get; }

    public string Domain => Address.Split('@')[^1];

    /// <summary>The shop's own people write from the shop's domain.</summary>
    public bool BelongsToStaff => Domain == "shop.example";

    public static Result<Email> Create(string address)
    {
        if (!address.Contains('@')) return new EmailIsMalformed();

        return new Email(address.Trim().ToLowerInvariant());
    }
}
```
<!-- /snippet -->

The rule that needs this knowledge reads like the owner's sentence:

<!-- snippet:koto/staff-rule -->
```csharp
if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();
```
<!-- /snippet -->

`Create` answers one question: is this string an email? It is the only way to get an `Email`, so every `Email`
in the program is already checked and spelled one way.

<details>
<summary>Without Koto — the check throws, and nothing in the signature says creation can fail</summary>

<!-- snippet:plain/value-object -->
```csharp
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    public Email(string address)
    {
        if (!address.Contains('@')) throw new EmailIsMalformedException();

        Address = address.Trim().ToLowerInvariant();
    }

    public string Address { get; }

    public string Domain => Address.Split('@')[^1];

    /// <summary>The shop's own people write from the shop's domain.</summary>
    public bool BelongsToStaff => Domain == "shop.example";
}
```
<!-- /snippet -->

<!-- snippet:plain/staff-rule -->
```csharp
if (email.BelongsToStaff) throw new StaffCannotRegisterAsCustomersException();
```
<!-- /snippet -->

</details>

### 2. A rule is one line

The requirement about cancelling is two conditions. Each is one line: the condition, and the error it returns.

<!-- snippet:koto/cancellation-window -->
```csharp
/// <summary>A customer may cancel an order this long after placing it.</summary>
public static readonly TimeSpan CancellationWindow = TimeSpan.FromMinutes(30);
```
<!-- /snippet -->

<!-- snippet:koto/cancel -->
```csharp
public Result Cancel(string reason, DateTimeOffset now)
{
    if (IsCancelled) return new OrderAlreadyCancelled(Id);
    if (now > CancellableUntil) return new CancellationWindowClosed(CancellableUntil);

    IsCancelled = true;
    AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
    return Result.Ok;
}

private DateTimeOffset CancellableUntil => PlacedAt + CancellationWindow;
```
<!-- /snippet -->

`Result` in the signature says the operation can refuse. The refusal cannot be forgotten: a call whose result
nobody reads does not compile.

<details>
<summary>Without Koto — the rules throw, and nothing in the signature says so</summary>

<!-- snippet:plain/cancel -->
```csharp
public void Cancel(string reason, DateTimeOffset now)
{
    if (IsCancelled) throw new OrderAlreadyCancelledException(Id);
    if (now > CancellableUntil) throw new CancellationWindowClosedException(CancellableUntil);

    IsCancelled = true;
    _events.Add(new OrderCancelled(Id, reason));
}

private DateTimeOffset CancellableUntil => PlacedAt + CancellationWindow;
```
<!-- /snippet -->

</details>

### 3. A refusal has a name and data

An error is not a string of text but a type. Its name is the rule that was broken; its properties are what the
client needs in order to react.

<!-- snippet:koto/cancel-errors -->
```csharp
public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record CancellationWindowClosed(DateTimeOffset ClosedAt)
    : Error("shop.order.cancellation-window-closed", "It is too late to cancel this order.");
```
<!-- /snippet -->

The list of errors reads as the list of rules. The code of an error stays the same even when its wording changes.

<details>
<summary>Without Koto — an exception class per rule, its data kept in sync by hand</summary>

<!-- snippet:plain/errors -->
```csharp
public abstract class ShopException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>The request field the error belongs to; set by whoever knows the request.</summary>
    public string? Field { get; set; }

    /// <summary>The data of the rule, by wire name. Kept in sync with the constructor by hand.</summary>
    public virtual IReadOnlyDictionary<string, object?> Details { get; } = new Dictionary<string, object?>();
}

public sealed class OrderHasNoLinesException()
    : ShopException("shop.order.no-lines", "An order needs at least one line.");

public sealed class OrderHasTooManyLinesException(int maxLines)
    : ShopException("shop.order.too-many-lines", $"An order can hold at most {maxLines} lines.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["maxLines"] = maxLines };
}

public sealed class OrderAlreadyCancelledException(Guid orderId)
    : ShopException("shop.order.already-cancelled", "The order is already cancelled.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["orderId"] = orderId };
}

public sealed class CancellationWindowClosedException(DateTimeOffset closedAt)
    : ShopException("shop.order.cancellation-window-closed", "It is too late to cancel this order.")
{
    public override IReadOnlyDictionary<string, object?> Details { get; } =
        new Dictionary<string, object?> { ["closedAt"] = closedAt };
}
```
<!-- /snippet -->

</details>

### 4. A use case is three statements

Find the order, ask it, return what it said. No `try` and `catch`, no HTTP statuses, no mapping: that is the
library's job.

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

What the domain answered is the answer of the use case: `return order.Cancel(…)` passes it on whole.

<details>
<summary>Without Koto — the envelope, the correlation id and the status of every rule are yours to write</summary>

<!-- snippet:plain/handler -->
```csharp
public async Task CancelOrderAsync(Guid orderId, CancelOrderRequest request, CancellationToken ct)
{
    if (request.Reason is null) throw new ValueIsRequiredException { Field = "reason" };
    var order = await orders.FindAsync(orderId, ct)
        ?? throw new OrderNotFoundException(orderId);

    order.Cancel(request.Reason, clock.GetUtcNow());
}
```
<!-- /snippet -->

<!-- snippet:plain/envelope -->
```csharp
/// <summary>One shape for every refusal, so clients have a single thing to parse; a success is the result itself.</summary>
public sealed record Envelope(
    bool Success,
    object? Result,
    IReadOnlyList<EnvelopeError> Errors,
    string? CorrelationId,
    DateTimeOffset Timestamp);

public sealed record EnvelopeError(string Code, string Message, string? Field, IReadOnlyDictionary<string, object?> Details)
{
    public static EnvelopeError From(ShopException error) =>
        new(error.Code, error.Message, error.Field, error.Details);
}

public static class Reply
{
    public static IResult Ok(object result) => Results.Ok(result);

    public static IResult NoContent() => Results.NoContent();

    public static Envelope Fail(HttpContext http, IEnumerable<EnvelopeError> errors) =>
        new(false, null, [.. errors], http.CorrelationId(), http.Now());

    public static string? CorrelationId(this HttpContext http) =>
        http.Items[CorrelationIdMiddleware.Key] as string;

    public static DateTimeOffset Now(this HttpContext http) =>
        http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
}
```
<!-- /snippet -->

<!-- snippet:plain/error-handling -->
```csharp
/// <summary>Turns exceptions into the envelope. The status of every rule is decided here, far from the rule.</summary>
public sealed class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http)
    {
        try
        {
            await next(http);
        }
        catch (SeveralRulesBrokenException several)
        {
            await WriteAsync(http, StatusOf(several.Errors[0]), several.Errors);
        }
        catch (ShopException broken)
        {
            await WriteAsync(http, StatusOf(broken), [broken]);
        }
        catch (Exception unexpected)
        {
            logger.LogError(unexpected, "Unhandled exception");
            http.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await http.Response.WriteAsJsonAsync(Reply.Fail(http,
                [new EnvelopeError("shop.server.unexpected", "Something went wrong.", null, new Dictionary<string, object?>())]));
        }
    }

    private static int StatusOf(ShopException error) => error switch
    {
        CustomerNotFoundException or OrderNotFoundException => StatusCodes.Status404NotFound,
        OrderAlreadyCancelledException or EmailAlreadyRegisteredException => StatusCodes.Status409Conflict,
        _ when error.Code.StartsWith("general.") || error.Code.StartsWith("validation.") => StatusCodes.Status400BadRequest,
        _ => StatusCodes.Status422UnprocessableEntity,
    };

    private static Task WriteAsync(HttpContext http, int status, IReadOnlyList<ShopException> errors)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(Reply.Fail(http, errors.Select(EnvelopeError.From)));
    }
}
```
<!-- /snippet -->

</details>

### 5. What the client receives

The customer was a minute late. You did not write this answer: the status (`422`), the shape, the code of the
error and its data were put together by the library.

`POST /orders/{id}/cancel` → `422`

<!-- snippet:reply/late-cancellation -->
```json
{
  "success": false,
  "result": null,
  "errors": [
    {
      "code": "shop.order.cancellation-window-closed",
      "message": "It is too late to cancel this order.",
      "field": null,
      "details": { "closedAt": "2026-11-29T12:30:00+00:00" }
    }
  ],
  "correlationId": "trace-42",
  "timestamp": "2026-11-29T12:31:00+00:00"
}
```
<!-- /snippet -->

The shape is the same for every error of every service, so a client reads all of them with the same code.

### 6. A test reads like the requirement

The rule is named by the type of its error, and the data of the error is checked on the same line.

<!-- snippet:koto/test-window -->
```csharp
[Fact]
public void An_order_cannot_be_cancelled_once_the_window_has_closed()
{
    var order = OrderPlacedAtNoon();

    order.Cancel("Too late", now: Noon.AddMinutes(31)).Should().BeFailureWith<CancellationWindowClosed>()
        .Which.ClosedAt.Should().Be(Noon.AddMinutes(30));

    order.IsCancelled.Should().BeFalse();
    order.Should().NotHaveRaised<OrderCancelledDomainEvent>();
}
```
<!-- /snippet -->

The requirement, the code and the test use the same words, so there is no document to keep next to the code.

### And around it

The rest of the service is just as short. The whole of it, and the same service without Koto, is in
[`samples/`](samples/).

**An endpoint names the route.** Binding, the envelope and the status come with the base class.

<!-- snippet:koto/endpoint -->
```csharp
public sealed class CancelOrderEndpoint : CommandEndpoint<CancelOrderCommand>
{
    public override void Configure()
    {
        Post("/orders/{orderId}/cancel");
        AllowAnonymous();
    }
}
```
<!-- /snippet -->

**A value is parsed once.** The email rule lives once, in `Email.Create`: the handler parses the field, binds a
refusal to it (`ForField`) and works with the email from then on. A validator checks only what never reaches the
domain, such as the paging of a query (a page left out is already refused by binding: the type requires it); when a request is wrong in
several places, every error comes back, not the first one.

<!-- snippet:koto/validator -->
```csharp
public sealed class FindOrdersValidator : AbstractValidator<FindOrdersQuery>
{
    public const int MaxPageSize = 100;

    public FindOrdersValidator()
    {
        RuleFor(query => query.Page).GreaterThanOrEqualTo(1);
        RuleFor(query => query.PageSize).InclusiveBetween(1, MaxPageSize);
    }
}
```
<!-- /snippet -->

**An answer can be kept ready.** A read model is the answer of a query stored as a row per key. Whoever changes what
it shows asks for its refresh (`readModels.Refresh<CustomerOrdersProjection, CustomerId>(placed.CustomerId)` in a
handler of the domain event); the commit runs the projection once, in the transaction of the command, however many
events asked. The query is one read, and its GET answers `304 Not Modified` to a client that already has the answer.

<!-- snippet:koto/read-model-projection -->
```csharp
public sealed class CustomerOrdersProjection(IOrderRepository orders, ICustomerOrdersStore store)
    : IReadModelProjection<CustomerId>
{
    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<CustomerId> customers, CancellationToken ct)
    {
        foreach (var customer in customers)
            store.Save(CustomerOrders.Of(customer, await orders.OfCustomerAsync(customer, ct)));

        return AppResult.Ok;
    }
}
```
<!-- /snippet -->

**The structure keeps itself honest.** One test line per guarantee: the domain knows no infrastructure, the use
cases know no database, every error code is valid and unique. Another test keeps a
[map of the domain](samples/Shop/docs/domain-map.md) — aggregates, operations, events, errors, use cases —
generated from the code.

<!-- snippet:koto/architecture -->
```csharp
[Fact]
public void The_domain_depends_on_nothing_but_Koto_Domain() =>
    Layers.DomainShouldBePure(typeof(Order).Assembly);

[Fact]
public void The_use_cases_know_no_infrastructure() =>
    Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);

[Fact]
public void Every_error_has_a_valid_and_unique_code() =>
    ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
```
<!-- /snippet -->

---

## Getting started

```bash
dotnet add package Koto.Domain --prerelease
dotnet add package Koto.Application --prerelease
dotnet add package Koto.Api.FastEndpoints --prerelease
dotnet add package Koto.Testing --prerelease
```

Four projects, each with one job:

| Project | Holds | Koto packages |
|---|---|---|
| `MyService.Domain` | the model: aggregates, value objects, errors, events | `Koto.Domain` |
| `MyService.Application` | the use cases: commands, queries, handlers | `Koto.Application`, `Koto.Validation` |
| `MyService.Infrastructure` | storage, messaging, calls to other services | `Koto.Infrastructure.EFCore`, … |
| `MyService.Api` | routes and wiring | `Koto.Api.FastEndpoints`, `Koto.Observability` |

`Program.cs`:

<!-- snippet:koto/wiring -->
```csharp
builder.Services.AddKotoApi();
builder.Services.AddFastEndpoints();
builder.Services.AddKotoApplication(
    behaviors => behaviors.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);
```
<!-- /snippet -->

```csharp
var app = builder.Build();
app.UseKotoApi();              // correlation id, unexpected errors as the envelope
app.UseKotoFastEndpoints();    // the endpoints
```

Add `AddKotoEFCore<TContext>()` with `AddTransactionBehavior()`, `AddKotoWolverine(...)`,
`AddKotoMarten(...)`, `AddKotoObservability()` or `AddKotoScheduling(...)` as the service grows.

The current line is **0.5.0-preview**. It changes the error model of 0.4:
[0.4 → 0.5 migration guide](docs/migrations/0.4-to-0.5.md).

---

## Packages

| Package | Purpose |
|---|---|
| [`Koto.Domain`](https://www.nuget.org/packages/Koto.Domain) | `AggregateRoot`, `EventSourcedAggregateRoot`, `ValueObject`, `Result`, the `Error` catalog, strongly-typed IDs. No dependencies |
| [`Koto.Application`](https://www.nuget.org/packages/Koto.Application) | Commands, queries, the dispatcher and its pipeline, `AppResult`, `Envelope`, `IRepository`, `IUnitOfWork` |
| [`Koto.Validation`](https://www.nuget.org/packages/Koto.Validation) | FluentValidation rules that call the domain: `MustBeValueObject`, `MustBeValueObjectOrNull`, `MustBePresent` |
| [`Koto.Infrastructure.EFCore`](https://www.nuget.org/packages/Koto.Infrastructure.EFCore) | EF Core context, repositories, unit of work, outbox |
| [`Koto.EventSourcing.Marten`](https://www.nuget.org/packages/Koto.EventSourcing.Marten) | Storage for event-sourced aggregates on PostgreSQL |
| [`Koto.Infrastructure.Http`](https://www.nuget.org/packages/Koto.Infrastructure.Http) | Calling another service and reading its envelope into a `Result` |
| [`Koto.Messaging.Wolverine`](https://www.nuget.org/packages/Koto.Messaging.Wolverine) | Integration events and commands over Kafka |
| [`Koto.Messaging.Wolverine.Postgres`](https://www.nuget.org/packages/Koto.Messaging.Wolverine.Postgres) | Durable outbox and consumer idempotency on PostgreSQL |
| [`Koto.Api.AspNetCore`](https://www.nuget.org/packages/Koto.Api.AspNetCore) | `AppResult` → the envelope for Minimal API and MVC |
| [`Koto.Api.FastEndpoints`](https://www.nuget.org/packages/Koto.Api.FastEndpoints) | Command and query endpoints |
| [`Koto.Observability`](https://www.nuget.org/packages/Koto.Observability) | Serilog and OpenTelemetry in one call |
| [`Koto.Scheduling`](https://www.nuget.org/packages/Koto.Scheduling) | Scheduled and batch jobs on Quartz.NET |
| [`Koto.Testing`](https://www.nuget.org/packages/Koto.Testing) | Assertions for results and aggregates, layer checks, the error catalog, the domain map |
| [`Koto.Testing.Integration`](https://www.nuget.org/packages/Koto.Testing.Integration) | Test authentication, `Eventually`, a raw-JSON Kafka producer |

---

## Skill for coding agents

Koto ships an [Agent Skill](https://agentskills.io) in [`skills/koto/`](skills/koto/): the conventions, the
wiring and the migration checklist, so that Claude Code, Codex, Cursor and other agents write Koto code
instead of guessing from memory of other libraries.

```bash
npx skills add arigatory/Koto --skill koto                      # add -g for all projects
npx skills add arigatory/Koto@v0.5.0-preview.12 --skill koto     # pin the skill to the version you compile against
```

Or clone the repository and link the folder, so the skill follows the checkout:

```bash
git clone https://github.com/arigatory/Koto.git ~/src/Koto
ln -s ~/src/Koto/skills/koto ~/.claude/skills/koto
```

---

## Documentation

- [`samples/`](samples/) — a complete small service, and the same service without Koto
- Per-package guides: `src/<Package>/README.md`, also shown on each package's nuget.org page
- Migration guides: [`docs/migrations/`](docs/migrations/)
- Decisions and their reasons: [`adr/`](adr/)
- Principles in depth: [`docs/principles/`](docs/principles/)

---

## Principles

**The code is the specification.** Rules, errors and use cases are named in the code the way the business
names them. A test builds the map of the domain from the code, so no document sits next to it going stale.

**Always valid.** A domain object cannot exist in a wrong state: the only way in is a factory that can refuse.

**A refusal is a value.** No exceptions for what is expected. Every error is a type with a stable code and its
data, and all of them reach the client in one response shape.

**Mistakes fail early.** A command without a handler stops the application at start. A domain that references
a database fails a one-line test. A result nobody reads is a compile error.

---

## License

MIT
