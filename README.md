# Koto

Building blocks for .NET services whose domain code reads like the specification.

---

## What it is

Business software is hard because the business is complicated — not because of HTTP, transactions or JSON.
Koto takes the second kind of complexity off your hands so the first kind can be written down plainly:
a rule is one line, an error is a named type, a use case is three statements.

Koto is a set of small NuGet packages over free .NET libraries — EF Core, Wolverine, Marten, FastEndpoints.
Take the ones you need.

Every example below is copied by a script from [`samples/Shop`](samples/), a service that compiles and is
tested on every commit. Under each one is the same thing written without Koto.

## What it looks like

### A rule is one line

A condition, and the error it returns. `Result` in the signature says the operation can refuse.

<!-- snippet:koto/rules -->
```csharp
public static Result<Order> Place(CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)
{
    if (lines.Count == 0) return new OrderHasNoLines();
    if (lines.Count > MaxLines) return new OrderHasTooManyLines(MaxLines);

    var order = new Order(OrderId.New(), customerId, lines, placedAt: now);
    order.AddDomainEvent(new OrderPlacedDomainEvent(order.Id, customerId));
    return order;
}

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

<details>
<summary>Without Koto — the rules throw, and nothing in the signature says so</summary>

<!-- snippet:plain/aggregate -->
```csharp
/// <summary>What a customer asked the shop to deliver.</summary>
public sealed class Order
{
    /// <summary>An order holds at most this many lines.</summary>
    public const int MaxLines = 20;

    /// <summary>A customer may cancel an order this long after placing it.</summary>
    public static readonly TimeSpan CancellationWindow = TimeSpan.FromMinutes(30);

    // Domain events are collected by hand; something else has to remember to publish and clear them.
    private readonly List<object> _events = [];

    public Order(Guid customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)
    {
        if (lines.Count == 0) throw new OrderHasNoLinesException();
        if (lines.Count > MaxLines) throw new OrderHasTooManyLinesException(MaxLines);

        Id = Guid.NewGuid();
        CustomerId = customerId;
        Lines = lines;
        PlacedAt = now;
        _events.Add(new OrderPlaced(Id, customerId));
    }

    public Guid Id { get; }

    public Guid CustomerId { get; }

    public IReadOnlyList<OrderLine> Lines { get; }

    public DateTimeOffset PlacedAt { get; }

    public bool IsCancelled { get; private set; }

    public IReadOnlyList<object> Events => _events;

    public void Cancel(string reason, DateTimeOffset now)
    {
        if (IsCancelled) throw new OrderAlreadyCancelledException(Id);
        if (now > CancellableUntil) throw new CancellationWindowClosedException(CancellableUntil);

        IsCancelled = true;
        _events.Add(new OrderCancelled(Id, reason));
    }

    private DateTimeOffset CancellableUntil => PlacedAt + CancellationWindow;
}
```
<!-- /snippet -->

</details>

### An error is a type

The list of errors is the list of rules. A record's properties are the data the client gets.

<!-- snippet:koto/errors -->
```csharp
public sealed record OrderHasNoLines()
    : Error("shop.order.no-lines", "An order needs at least one line.");

public sealed record OrderHasTooManyLines(int MaxLines)
    : Error("shop.order.too-many-lines", $"An order can hold at most {MaxLines} lines.");

public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record CancellationWindowClosed(DateTimeOffset ClosedAt)
    : Error("shop.order.cancellation-window-closed", "It is too late to cancel this order.");
```
<!-- /snippet -->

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

### A value that cannot be wrong

There is no way to hold an `Email` that is not an email: the only way in is `Create`, and `Create` parses —
it turns a string into an `Email` or into the reason it is not one. And what the shop
knows about an address lives with the address, so the rule that needs it reads as a sentence:
`if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();`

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

### A use case is what it says

Load, ask the aggregate, return what it said. A domain outcome is the handler's answer as it is.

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

That is all there is to write. A customer who is a minute late gets `422` and this answer — the code, the
message and the data of the rule that refused, in the same shape for every error of every service:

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

When a request can be wrong in several places, every error comes back, not the first one:

<!-- snippet:koto/all-errors -->
```csharp
var lines = Result.Traverse(command.Lines, line => OrderLine.Create(line.Product, line.Quantity));
if (lines.IsFailure) return lines.Errors.ForField(nameof(command.Lines));
```
<!-- /snippet -->

<details>
<summary>Without Koto — collecting every error means catching them one by one</summary>

<!-- snippet:plain/all-errors -->
```csharp
// An exception stops at the first broken rule. To report every bad line, catch them one by one.
var lines = new List<OrderLine>();
var broken = new List<ShopException>();
foreach (var line in request.Lines ?? [])
{
    try
    {
        lines.Add(new OrderLine(line.Product, line.Quantity));
    }
    catch (ShopException rule)
    {
        rule.Field = "lines";
        broken.Add(rule);
    }
}

if (broken.Count > 0)
    throw new SeveralRulesBrokenException(broken);
```
<!-- /snippet -->

</details>

### An endpoint names the route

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

Every response has one shape. The status follows from the error code; the client branches on `success` and `code`.

```json
HTTP 200  { "success": true,  "result": null, "errors": [], "correlationId": "0f3c…", "timestamp": "2026-11-29T12:05:00Z" }

HTTP 409  { "success": false, "result": null,
            "errors": [ { "code": "shop.order.already-cancelled", "message": "The order is already cancelled.",
                          "field": null, "details": { "orderId": "7c9e…" } } ],
            "correlationId": "0f3c…", "timestamp": "2026-11-29T12:05:09Z" }
```

<details>
<summary>Without Koto — the envelope, the correlation id and the status of every rule are yours to write</summary>

<!-- snippet:plain/endpoint -->
```csharp
app.MapPost("/customers", async (RegisterCustomerRequest request, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.RegisterCustomerAsync(request, ct)));

app.MapPost("/orders", async (PlaceOrderRequest request, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.PlaceOrderAsync(request, ct)));

app.MapPost("/orders/{orderId:guid}/cancel", async (Guid orderId, CancelOrderRequest request, ShopService shop, HttpContext http, CancellationToken ct) =>
{
    await shop.CancelOrderAsync(orderId, request, ct);
    return Reply.Ok(http);
});

app.MapGet("/orders/{orderId:guid}", async (Guid orderId, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.GetOrderAsync(orderId, ct)));
```
<!-- /snippet -->

<!-- snippet:plain/envelope -->
```csharp
/// <summary>One response shape for every endpoint, so clients have a single thing to parse.</summary>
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
    public static IResult Ok(HttpContext http, object? result = null) =>
        Results.Json(new Envelope(true, result, [], http.CorrelationId(), http.Now()));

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
        { Field: not null } => StatusCodes.Status400BadRequest,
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

### Validation asks the domain

The rule lives once, in `Email.Create`. The validator calls it and binds the error to the request field.

<!-- snippet:koto/validator -->
```csharp
public sealed class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerValidator() =>
        RuleFor(command => command.Email).MustBeValueObject(Email.Create);
}
```
<!-- /snippet -->

### Tests read as the rules

<!-- snippet:koto/test -->
```csharp
[Fact]
public void An_order_can_be_cancelled_for_thirty_minutes()
{
    var order = OrderPlacedAtNoon();

    order.Cancel("Changed my mind", now: Noon.AddMinutes(30)).Should().BeSuccess();

    order.IsCancelled.Should().BeTrue();
    order.Should().HaveRaised<OrderCancelledDomainEvent>().Which.Reason.Should().Be("Changed my mind");
}

[Fact]
public void An_order_cannot_be_cancelled_once_the_window_has_closed()
{
    var order = OrderPlacedAtNoon();

    order.Cancel("Too late", now: Noon.AddMinutes(31)).Should().BeFailureWith<CancellationWindowClosed>()
        .Which.ClosedAt.Should().Be(Noon.AddMinutes(30));

    order.IsCancelled.Should().BeFalse();
    order.Should().NotHaveRaised<OrderCancelledDomainEvent>();
}

[Fact]
public void An_order_cannot_be_cancelled_twice()
{
    var order = OrderPlacedAtNoon();
    order.Cancel("Changed my mind", Noon).Should().BeSuccess();

    order.Cancel("Again", Noon).Should().BeFailureWith<OrderAlreadyCancelled>()
        .Which.OrderId.Should().Be(order.Id);
}
```
<!-- /snippet -->

### The structure keeps itself honest

One line per guarantee: the domain knows no infrastructure, the use cases know no database, every error
code is valid and unique.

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

Two more guarantees come from the compiler and need no test. A result cannot be dropped —
`order.Cancel(reason, now);` on a line of its own is the error `KOTO001` — and `FirstError` cannot be returned
in place of all the errors (`KOTO002`). The analyzers arrive with the packages.

And one more keeps a map of the domain — aggregates, operations, events, errors, use cases — generated
from the code, so nobody maintains a specification next to it:
[`samples/Shop/docs/domain-map.md`](samples/Shop/docs/domain-map.md).

<!-- snippet:koto/domain-map -->
```csharp
[Fact]
public void The_domain_map_is_up_to_date() =>
    DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);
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
    behaviors => behaviors.AddLoggingBehavior().AddValidationBehavior(),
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
| [`Koto.Validation`](https://www.nuget.org/packages/Koto.Validation) | FluentValidation rules that call the domain: `MustBeValueObject` |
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
npx skills add arigatory/Koto@v0.5.0-preview.2 --skill koto     # pin the skill to the version you compile against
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
names them. What a document would say, a type or a test says — and it cannot go out of date.

**Always valid.** A domain object cannot exist in a wrong state: the only way in is a factory that can refuse.

**No exceptions for what is expected.** A refusal is a value. Exceptions are for what nobody planned.

**Errors are types.** Every error is a record with a stable code; its properties are the data it promises.

**One response shape.** `{ success, result, errors, correlationId, timestamp }` on every transport.

**Mistakes fail early.** A missing handler stops the application at start. A domain that references a
database fails a one-line test. The library prefers a compile error to a convention.

---

## License

MIT
