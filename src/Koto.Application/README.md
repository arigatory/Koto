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
| `ICqrsDispatcher` | Dispatches commands and queries through the pipeline; a command sent inside a command or a domain event handler throws `NestedCommandException` |
| `IDomainEventHandler<TEvent>` / `DomainEventDispatcher` | A rule "when X, do Y", run in the transaction of the command that raised the event (ADR-040) |
| `IReadModelProjection<TKey>` / `IReadModels` | A read model kept in the transaction of the command: a handler asks for the refresh of a key, the commit runs each projection once with all its keys (ADR-045) |
| `IPipelineBehavior<TRequest, TResponse>` | Middleware for the CQRS pipeline |
| `KotoApplicationOptions` | Opt-in behaviors (`AddLoggingBehavior()`, `AddTransactionBehavior(maxAttempts, slowTransaction)`, `AddBehavior(type)`), `ValidateHandlers` |
| `LoggingBehavior<,>` / `TransactionBehavior<,>` | Built-in behaviors; `LoggingBehavior.HasLogged(exception)` tells code that catches a command's exception (a consumer) whether the behavior already wrote it at `Error` |
| `IUnitOfWork` / `IRepository<TAgg, TId>` / `ICommitParticipant` | Persistence ports implemented by infrastructure; the unit of work is the only thing that commits |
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
| `ValidateKoto()` / `IKotoStartupCheck` | Runs the wiring checks now (consoles, tests); the contract other Koto packages add their checks through |

## Register

```csharp
builder.Services.AddKotoApplication(
    o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),  // order = execution order
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);           // registers validators
```

`AddKotoApplication` also registers `TimeProvider.System` for handlers that take the time (a clock registered
before it wins — a fake one in tests).

Wiring mistakes stop the application before the first command, with a message that says what to write:

- at registration: a command or query in the scanned assemblies has no handler, or more than one; declares a
  result wrapper as its result (`ICommand<Result<Guid>>` instead of `ICommand<Guid>`); declares a nullable result
  (`IQuery<OrderDto?>` — `AppResult` never carries `null`: answer with a typed not-found error of the catalog); a query
  handler takes `IUnitOfWork` (a query that writes is a command; the check reads the handler's own constructor
  parameters, so a unit of work behind another service is not seen, and `ValidateHandlers = false` turns the check off)
  or `IReadModels` (nothing commits after a query, so a refresh asked for there would never run);
- before the first command: `AddTransactionBehavior()` without a registered `IUnitOfWork`; a registered
  `IUnitOfWork` without `AddTransactionBehavior()` — every command would answer success and nothing would be
  committed; behaviors out of
  order, across every `AddKotoApplication` call (Logging outside Transaction; with `Koto.Validation`, Validation
  between them); a handler, a projection of a read model or a behavior whose dependencies cannot be resolved (`AddLoggingBehavior()` without
  `services.AddLogging()`, a repository nobody registered) — read from constructors, nothing is built, so a service
  that needs the request (a current user) is fine; a domain event without an `IDomainEventHandler<TEvent>` and
  without `[NoHandler]`, or a marked one that has a handler; and the checks other packages add (`Koto.Validation`: a validator
  that would never run). A failed check is reported again by every dispatch without running the checks again.

The second group runs when the generic host starts. Without one — a console, a worker, a test — call
`provider.ValidateKoto()` after `BuildServiceProvider()`; otherwise the first dispatch runs it. The dispatcher is
scoped: create a scope per command (`provider.CreateScope()`).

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

A result of an interface type does not convert by itself (a C# rule): for `IQuery<IReadOnlyList<T>>` write
`return AppResult<IReadOnlyList<T>>.Success(found);`.

## Envelope — the shape of a refusal; the whole answer on transports without a status

```jsonc
// SignalR / Kafka reply: success too; on HTTP a success is the bare result (ADR-041)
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

On HTTP a success is the result itself (a void command: 204) and only a failure is the envelope, sent as
`Envelope<object?>` ([ADR-041](https://github.com/arigatory/Koto/blob/main/adr/ADR-041-http-success-without-envelope.md));
on another transport (SignalR, a Kafka reply) `ToEnvelope` is the whole answer and `success` is the discriminator.
`ToEnvelope<T>` on a typed transport (a hub method returning `Envelope<Guid>`) yields `default(T)` on failure, so prefer
reference DTOs there. `field` is camelCased per path segment to match the JSON the client sent. HTTP status codes are
chosen by the API layer (`Koto.Api.AspNetCore`) from the code alone (`ErrorHttpStatus.Of(code)`).

## Pipeline behaviors

Behaviors are resolved against the **concrete** command/query type: an open-generic registration
like `ValidationBehavior<,>` closes over `PlaceOrderCommand` at dispatch time, so
`IValidator<PlaceOrderCommand>` is discovered. A behavior can also target a single request by
implementing `IPipelineBehavior<PlaceOrderCommand, AppResult<Guid>>`.

`TransactionBehavior` opens the unit of work (a database transaction held while the handler runs), commits on success
and rolls back on a failed `AppResult` or an exception — the handler's own SQL included. Every command runs in it, and
only the behavior commits: `IUnitOfWork.CommitAsync` called by the handler or a domain event handler while the
transaction is open throws, on EF Core, Marten and the in-memory store of Koto.Testing alike. A write that must survive
a refusal (a counter of failed attempts) belongs to a success: the command returns an outcome that says what happened,
and the endpoint answers it with the refusal. A command that writes nothing is a query.

A lost write race is a result, not a 500. When the save meets a concurrent change (`System.Data.DBConcurrencyException`,
which the EF Core and Marten units of work throw, or SQLSTATE `40001` / `40P01` / `55P03`), the behavior rolls the
attempt back — tracked changes, SQL, the events waiting for the commit — and runs the handler again **in the same DI
scope**, up to `AddTransactionBehavior(maxAttempts: 5)` times, then answers `AggregateConflict`
(`general.aggregate.conflict`, 409).
Before each repeat it waits a random 5–25 ms times the number of the attempt that lost (jitter: the second attempt
waits 5–25 ms, the third 10–50 ms), so the requests that collided do not meet again at once. The
repeat sees what the request put into the scope (the current user, the tenant); behaviors registered before
`TransactionBehavior` (logging, validation) run once. A unique violation (`23505`) is repeated the same way — on the next
attempt the handler usually sees the winning row and answers with its own error — and ends as `AggregateAlreadyExists`
(`general.aggregate.already-exists`, 409). A handler may run more than once, so whatever it does outside the database (an HTTP call, an e-mail) must be idempotent.

A repeat is visible without being loud: the request counts once in `koto.requests`; each lost race adds a `koto.conflict`
event to the request's span and counts in `koto.conflicts` (`koto.conflict.outcome`: `retried` / `gave-up`), the span
gets `koto.attempts`, and the log gets one `Debug` line without a stack trace (EF Core's own line about the failed
statement is lowered to `Debug` without the exception as well, see Koto.Infrastructure.EFCore). When the attempts run
out, the command says so once at `Warning` (`TransactionBehavior[1104]`, "lost the race 5 times (…) and gave up") with
what helps, and the failed result is logged at `Information` like any other.

### Locking two aggregates

A command that changes two aggregates other commands change at the same time — a transfer from one account to another —
loses races under load: each waits for the other's rows, the loser repeats, opposite transfers deadlock. The command
locks both first, once, at the start of the handler, before reading either:

```csharp
await accounts.LockAsync([command.From, command.To], ct);
```

A transfer itself is an aggregate of its own with its id from the client: the command creates it, the handlers of its
domain event change the two accounts, and the same request sent again is answered by the stored transfer
([samples/Bonus](https://github.com/arigatory/Koto/tree/main/samples/Bonus)). A command that changes the sender itself
would move the points again on a client's retry.

`IRepository.LockAsync` / `IEventSourcedRepository.LockAsync` lock the rows in the order of their ids until the command
commits or rolls back, so the commands wait in turn instead of conflicting, and never in a circle. A lock waits at most
two seconds in all, however many commands hold the rows in turn; then the attempt loses the race (`55P03`) and is
repeated, and after `maxAttempts` the command answers 409: an overloaded aggregate refuses instead of making its
callers wait. Koto's repositories implement it (EF Core on
PostgreSQL, Marten, `InMemoryRepository` of Koto.Testing); a hand-written repository throws `NotSupportedException`
until it does. `LockAsync` throws `InvalidOperationException` outside the transaction of a command, when called a second
time in the same transaction (put every id into one call), and over an aggregate the unit of work has already read (its
version was read before the lock). When the second id is known only after reading the first aggregate, read the id
without the aggregate first (a query), then lock both and load them; if the reference differs now,
`throw new DBConcurrencyException(…)` and the command repeats. If a domain event handler finds the second aggregate, move
that lookup into the command the same way, or make the second change an integration event.

Every attempt records how long it held its transaction in `koto.transaction.duration` (`koto.transaction.outcome`:
`committed` / `rolled-back`); one held longer than `AddTransactionBehavior(slowTransaction: …)` (default 500 ms,
`Timeout.InfiniteTimeSpan` turns it off) is logged at `Warning` (`TransactionBehavior[1102]`): its connection was taken
from the pool all that time. The warning says what the attempt did: with Koto.Observability every `HttpClient` from
`IHttpClientFactory` is watched (`CommandTransaction.CountOutgoingCall()`, `services.WatchOutgoingCalls()`), so it gives
the number of HTTP calls made inside the transaction (make them before or after the command), or says there were none:
the command waited for rows or ran long queries. Calls of other kinds (SMTP, gRPC) are not seen. Without Koto.Observability
the warning says the calls are not counted. An attempt that lost a race for a row (a deadlock, a serialization failure, a lock
timeout, a row changed by another command) spent its time waiting for that row, and its warning says so instead
(`TransactionBehavior[1103]`, "it waited for a row lock"): commands that change the same aggregates at the same time
wait for each other, and a deadlock costs PostgreSQL's `deadlock_timeout` (1 s). A short computation without network or side effects between the read and the write
(a password hash, tens of milliseconds) may stay inside, as long as a rate limiter stands before the command.

When a command gives up on a unique violation, Warning 1104 names the key in the database's words, e.g.
`23505: duplicate key value violates unique constraint "IX_Users_Email"`. Only the first line of the message is logged:
the values of the row (PostgreSQL's `DETAIL`) stay out of the log.

## Domain events

A domain event does not leave the transaction (ADR-040). `IUnitOfWork.CommitAsync` saves the changes, takes the
events off the aggregates and hands them to their `IDomainEventHandler<TEvent>`s (`DomainEventDispatcher`) in the same
transaction, before it commits:

<!-- snippet:bonus/transfer-handlers -->
```csharp
/// <summary>The sender gives the points: refused when frozen or short of points, and so is the transfer.</summary>
public sealed class DebitTheSender(IAccountRepository accounts) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        var sender = await accounts.GetByIdAsync(made.From, ct);
        if (sender is null) return new AccountNotFound(made.From.Value);

        return sender.Send(made.Points);
    }
}

/// <summary>The recipient takes the points: refused when frozen, and so is the transfer.</summary>
public sealed class CreditTheRecipient(IAccountRepository accounts) : IDomainEventHandler<TransferMadeDomainEvent>
{
    public async Task<AppResult> HandleAsync(TransferMadeDomainEvent made, CancellationToken ct)
    {
        var recipient = await accounts.GetByIdAsync(made.To, ct);
        if (recipient is null) return new AccountNotFound(made.To.Value);

        return recipient.Receive(made.Points);
    }
}
```
<!-- /snippet -->

- A handler handles one concrete event: Koto finds handlers by the exact type of the event, so a handler of
  `DomainEvent`, of an abstract event, of an interface or of an event that other events derive from would not run for
  them — the service does not start with one. Make a shared base `abstract`, handle each concrete event, and put the
  common code in a service the handlers call. If the base is raised itself, give both an abstract base. Handlers
  registered by hand are checked too, except factory registrations.
- A handler may change other aggregates through their repositories and publish integration events. Several handlers
  of one event run in the order of their full type names; events its changes raise are handled in the next round, up
  to `DomainEventDispatcher.MaxRounds` (10): a longer chain is a cycle and stops the commit with the chain in the message.
- A failed result refuses the whole command: `DomainEventRefusedException` rolls everything back, and
  `TransactionBehavior` answers the command with the handler's errors. An exception rolls back and reaches the caller.
- A handler does not call other systems and does not send commands (`NestedCommandException`): what must happen after
  the commit is an integration event — also when only this service consumes it (a letter, a cache entry): that is the
  normal road, and the event is versioned, since it waits in the message store across deployments. A command never sends a command either; the caller (an endpoint, a job, a
  consumer) sends commands one after another, each in its own transaction.
- `AddKotoApplication` finds handlers in the scanned assemblies and checks their dependencies at start. Mark an event
  nothing reacts to with `[NoHandler]` (Koto.Domain); every other event needs a handler. The mark is inherited: an
  event-sourced aggregate marks one base type of its events, and an event of it that gains a handler derives from
  `DomainEvent` directly. The events checked are those of the domain: the scanned assemblies and the assemblies of the
  types their handlers and repositories name (`KotoApplicationAssemblies.DomainAssemblies`), not every referenced one.

### A unit of work of your own

`Koto.Infrastructure.EFCore`, `Koto.EventSourcing.Marten` and `Koto.Testing` bring theirs. A store of your own
implements `IUnitOfWork` (registered as scoped). `MyStore` below stands for your storage:

```csharp
public sealed class MyUnitOfWork(MyStore store, DomainEventDispatcher domainEvents, IEnumerable<ICommitParticipant> participants)
    : IUnitOfWork
{
    public Task BeginTransactionAsync(CancellationToken ct = default) => store.BeginAsync(ct);

    public async Task CommitAsync(CancellationToken ct = default)
    {
        CommandTransaction.EnsureTheCommandCommits();   // the first line
        WolverineHandlerFlow.EnsureACommandWrites(typeof(MyStore));   // not a Wolverine handler saving by itself

        await domainEvents.DispatchAsync(async token =>
        {
            await store.SaveAsync(token);               // written, not committed: the handlers see it
            return store.TakeRaisedEvents();            // the aggregates' DomainEvents, then ClearDomainEvents()
        }, ct);

        // The read models the command asked for were refreshed in the same call, and saved by its last SaveAsync.

        foreach (var participant in participants)       // the consumer's mark "consumed"
            await participant.BeforeCommitAsync(store.Transaction, ct);

        await store.CommitAsync(ct);
    }

    public Task RollbackAsync(CancellationToken ct = default) => store.RollbackAndForgetAsync(ct);
}
```

- A unit of work calls `CommandTransaction.EnsureTheCommandCommits()` first thing in `CommitAsync`. It throws when the
  commit is not the one `TransactionBehavior` makes for the command whose transaction is open in this flow (a commit from
  the handler, from a domain event handler, from a unit of work of another scope). In the flow of a consumer's message it
  lets one commit through: the first successful attempt of the consumer's command.
- `RollbackAsync` also forgets what the attempt tracked: the command may run again in the same scope.
- A store that runs commands side by side passes its lock as the second argument,
  `DispatchAsync(save, (names, token) => store.LockAsync(names, token), ct)`: before the projections of the read models
  run, it gets one name per (projection, key) of the commit, sorted, and holds a lock on each until the transaction
  ends. Without it two commands that refresh one key at the same time can leave a row that misses one of their
  changes. A store that runs one command at a time needs none.
- A lost write race must surface as `System.Data.DBConcurrencyException` (or a `DbException` with SQLSTATE 40001,
  40P01, 55P03 or 23505): that is what `TransactionBehavior` repeats.
- With the Postgres store of processed messages, `store.Transaction` is the open `System.Data.Common.DbTransaction`.

A consumer of messages of your own (`IntegrationEventConsumerBase` does all of it) runs its two steps through
`CommandTransaction.OnlyTheCommandCommits(consumer, command, mark, step)`: computing the command (`command: null`, nothing
commits) and sending it (the type of the command). A commit participant reads `CommandTransaction.MarkOfTheMessage` to get
the `mark` for exactly that commit (a domain event handler of the commit gets `null`). A step does not run inside another
step.

## Read models

A read model is the answer of a query kept ready: a row per key, read with one indexed read. It is refreshed in the
transaction of the command that changed what it shows (ADR-045), so the next query already sees the change, and a
refused command leaves the row as it was.

Whoever knows about the change asks for the refresh, usually a handler of the domain event. Asking reads and writes
nothing:

<!-- snippet:koto/read-model-request -->
```csharp
public sealed class RefreshTheCustomersOrders(IReadModels readModels, IOrderRepository orders)
    : IDomainEventHandler<CustomerRegisteredDomainEvent>,
      IDomainEventHandler<OrderPlacedDomainEvent>,
      IDomainEventHandler<OrderCancelledDomainEvent>
{
    public Task<AppResult> HandleAsync(CustomerRegisteredDomainEvent registered, CancellationToken ct)
    {
        readModels.Refresh<CustomerOrdersProjection, CustomerId>(registered.CustomerId);
        return Task.FromResult(AppResult.Ok);
    }

    public Task<AppResult> HandleAsync(OrderPlacedDomainEvent placed, CancellationToken ct)
    {
        readModels.Refresh<CustomerOrdersProjection, CustomerId>(placed.CustomerId);
        return Task.FromResult(AppResult.Ok);
    }

    public async Task<AppResult> HandleAsync(OrderCancelledDomainEvent cancelled, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(cancelled.OrderId, ct);
        if (order is null) return new OrderNotFound(cancelled.OrderId.Value);

        readModels.Refresh<CustomerOrdersProjection, CustomerId>(order.CustomerId);
        return AppResult.Ok;
    }
}
```
<!-- /snippet -->

The projection builds the rows again from the state as it is in the transaction, all the keys of the commit in one
call:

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

The query reads the row and nothing else:

<!-- snippet:koto/read-model-query -->
```csharp
public sealed record GetCustomerOrdersQuery(Guid CustomerId) : IQuery<CustomerOrders>;

public sealed class GetCustomerOrdersHandler(ICustomerOrdersStore store)
    : IQueryHandler<GetCustomerOrdersQuery, CustomerOrders>
{
    public async Task<AppResult<CustomerOrders>> HandleAsync(GetCustomerOrdersQuery query, CancellationToken ct = default)
    {
        var orders = await store.FindAsync(new CustomerId(query.CustomerId), ct);
        if (orders is null) return new CustomerNotFound(query.CustomerId);

        return orders;
    }
}
```
<!-- /snippet -->

- **Once per commit.** The commit runs each projection that was asked for once, after the last domain event handler:
  a command that raises four events about one key refreshes it once. Several projections run in the order of their
  full type names.
- **In the transaction.** The projection sees the changes of the command as a domain event handler does, and the unit
  of work saves what it wrote with the command: all of it or nothing. A failed result refuses the whole command
  (`ReadModelRefusedException`; `TransactionBehavior` answers the command with the errors), an exception rolls back and
  reaches the caller.
- **One command at a time per key.** Two commands that change different aggregates of one key would each build the
  row without the other's change, and the later commit would keep a row that misses one, until the next change of
  that key. So before the projections run, Koto's units of work lock every (projection, key) of the commit until the
  transaction ends (an advisory lock on PostgreSQL, for EF Core and Marten; in memory for Koto.Testing): the second
  command waits for the first to commit and reads what it left. The wait is two seconds in all; then the attempt loses
  the race and the command repeats, as with `LockAsync`. The key is a value (an id, a string, a record of them):
  equal keys are one key, and its `ToString()`, taken in the invariant culture, tells two keys apart.
- **A projection only reads and writes its read model.** A domain event raised while the projections run stops the
  commit, and so does a request for another refresh; a command sent from a projection throws `NestedCommandException`.
  It builds the row from what is stored, so running it twice gives the same row: a repeated command needs nothing
  special, and a rebuild is a job that sends a command per batch of keys (each key takes a lock of the transaction, so
  a few hundred at a time).
- **What an attempt asked for dies with it.** A command repeated after a lost race asks again; a commit that failed
  leaves nothing for the next one of the scope. Asking where no commit would run the refresh throws: in the flow of a
  command outside its transaction (a pipeline behavior before `TransactionBehavior`, a consumer's `ToCommandAsync`)
  and after the read models of the commit were refreshed.
- **Wiring.** `AddKotoApplication` finds projections in the scanned assemblies and checks their dependencies at
  start. Asking for a projection nobody registered throws where it is asked for. A projection whose class lives in the
  infrastructure project is asked for by a port of the application: register it by hand,
  `services.AddScoped<IBoardProjection, BoardProjection>()`, and write `Refresh<IBoardProjection, BoardId>(id)`. A query
  handler that takes `IReadModels` stops the start.
- The command's span gets `koto.read_models.projections` and `koto.read_models.keys`.

Where the row is kept is the service's choice: a table of the `KotoDbContext`
([Koto.Infrastructure.EFCore](https://github.com/arigatory/Koto/tree/main/src/Koto.Infrastructure.EFCore#a-read-model)),
a Marten document, and `InMemoryReadModel<TKey, TModel>` of Koto.Testing in tests. On HTTP the answer of the query is
conditional: it carries an `ETag`, and a client that has it gets 304 (Koto.Api.FastEndpoints, Koto.Api.AspNetCore).

## Events

`IntegrationEvent` requires `OccurredAt`: the producer gives the time it has (`clock.GetUtcNow()` in a handler, the
domain's `now` in a domain event handler), the base reads no clock. `EventId` is created on first read and survives
serialization.

```csharp
await publisher.PublishAsync(new OrderPlacedIntegrationEvent(order.Id.Value) { OccurredAt = clock.GetUtcNow() }, ct);
```

## Pagination

`PagedList<T>` carries `Items`, `Page`, `PageSize`, `TotalCount`, `TotalPages`, `HasNextPage`,
`HasPreviousPage`. Return it from query handlers (`IQuery<PagedList<OrderDto>>`); materialize from
EF Core with `ToPagedListAsync` in `Koto.Infrastructure.EFCore`.

## Upgrading from 0.5.0-preview.11

Nothing to change in the code. New: read models kept in the transaction of the command, `IReadModelProjection<TKey>`
and `IReadModels` ([Read models](#read-models), ADR-045); `DomainEventDispatcher.DispatchAsync` has a second form that
takes the lock of the unit of work. A unit of work of your own keeps working as it is. Guide:
[From 0.5.0-preview.11 to preview.12](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview11-to-preview12).

## Upgrading from 0.5.0-preview.10

- `LockAsync` of Koto's repositories waits two seconds in all, as this README always said; before, rows that many
  commands held in turn could be waited for much longer. Guide: [From 0.5.0-preview.10 to preview.11](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview10-to-preview11).

## Upgrading from 0.5.0-preview.9

- A write conflict is a result: `TransactionBehavior` repeats the command (`AddTransactionBehavior(maxAttempts: 5)`),
  then answers `general.aggregate.conflict` / `general.aggregate.already-exists` (409). Its constructor takes
  `(IUnitOfWork, TransactionBehaviorOptions?, ILogger<…>?)`; the repeat runs in the request's own scope.
- Start-up checks: a registered `IUnitOfWork` without `AddTransactionBehavior()`,
  unresolvable dependencies of handlers and behaviors, a nullable query result. Outside the generic host:
  `provider.ValidateKoto()`. `TimeProvider.System` is registered for you.
- `IntegrationEvent.OccurredAt` is `required`; `IIntegrationEvent` gained `PartitionKey`. `IIntegrationEventPublisher`
  sends with the commit (`IIntegrationEventOutbox`).
- One `CorrelationContext` / `ICorrelationIdAccessor` here, for the whole library; `LoggingBehavior` logs success at `Debug`.
- Domain events are handled inside the commit by `IDomainEventHandler<TEvent>` (ADR-040); `DomainEventJson` is gone.
- `IDomainEventHandler<TEvent>` is no longer contravariant (`in` is gone): a handler of a base event or an interface
  stops the start instead of never running.
- `WithoutTransactions()`, `IUnitOfWork.HasActiveTransaction` / `CurrentTransaction` and nested commands are gone: a
  command sent inside a command throws `NestedCommandException` (ADR-042). `IEventSourcedRepository.SaveAsync` is gone.
- `AddTransactionBehavior(maxAttempts, slowTransaction)`: a transaction longer than the threshold (500 ms) is logged at
  `Warning` and measured in `koto.transaction.duration`.
- `ErrorHttpStatus.Of(code, fallback)`: the status comes from the code alone; a field-bound domain refusal is 422.
- `IRepository.LockAsync` / `IEventSourcedRepository.LockAsync` lock aggregates in the order of their ids; a lock
  timeout (`55P03`) is a lost race; `maxAttempts` defaults to 5.
- No command commits by itself any more: the marker for it is gone, every command runs in the transaction of
  `TransactionBehavior`, and `IUnitOfWork.CommitAsync` from a handler while it is open throws. A command that wrote
  and then refused returns an outcome instead; a call to another system moves before or after the command; a command
  that writes nothing becomes an `IQuery<T>`.
- A handler of an event that other events derive from, and a query handler that takes `IUnitOfWork`, stop the start.
- In the flow of a consumer's message only the consumer's command commits, once; new members of `CommandTransaction`
  (`OnlyTheCommandCommits`, `MarkOfTheMessage`) and the type `WolverineHandlerFlow`, which the storage packages ask before
  they save in a Wolverine handler.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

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
