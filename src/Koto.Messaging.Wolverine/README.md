# Koto.Messaging.Wolverine

Wolverine + Kafka implementation of Koto messaging abstractions.

## What's included

| Type | Purpose |
|---|---|
| `UseKotoKafka` / `PublishIntegrationEvents` / `ListenToIntegrationEvent<T>` | Convention bootstrap: transport, partitions, consumer group, routing by `Topic`, correlation, retry policy |
| `WolverineIntegrationEventPublisher` | `IIntegrationEventPublisher` → the outbox of the current unit of work: sent with the commit, dropped by a rollback |
| `UseKotoInProcessMessaging` | In-process handlers: discovery (without Koto's own handlers), durable local queues, correlation, the Koto retry policy, the storage check |
| `WolverineIntegrationCommandDispatcher` | `IIntegrationCommandDispatcher` → fire-and-forget + request/reply |
| `IntegrationEventConsumerBase<TEvent>` | Consumer base: the event → one command through `ICqrsDispatcher`, consumed once per `(consumer, EventId)`, the mark in the command's transaction |
| `IntegrationCommandConsumerBase<TCommand>` | Command consumer base: correlation from the envelope, logging |
| `CorrelationIdMiddleware` | Puts the incoming `Envelope.CorrelationId` into `CorrelationContext` (Koto.Application) for every handler |
| `IProcessedMessageStore` | Idempotency store: in-memory by default (Development only), durable PostgreSQL in [Koto.Messaging.Wolverine.Postgres](https://www.nuget.org/packages/Koto.Messaging.Wolverine.Postgres) |

## Setup

```csharp
// Program.cs
builder.Services.AddKotoWolverine();
builder.Services.AddPostgresProcessedMessageStore(connectionString);   // Koto.Messaging.Wolverine.Postgres

builder.UseWolverine(opts =>
{
    // transport + AutoProvision with 12 partitions per created topic + explicit consumer group
    // + correlation on every handler + handler discovery + default retry policy
    opts.UseKotoKafka(kafkaConnectionString, "orders", partitions: 12, typeof(SomeHandler).Assembly)
        .PublishIntegrationEvents(typeof(OrderPlaced).Assembly);     // route by `public const string Topic`
    opts.ListenToIntegrationEvent<PaymentProcessed>();
    // + opts.UseKotoDurableOutbox(pgConnectionString) from Koto.Messaging.Wolverine.Postgres
});
```

Every `IIntegrationEvent` of the contract assembly declares `public const string Topic = "service.event-name";`.
A type without the constant stops the application at start — better than events lost in silence.

**Partitions** (required): the partition count caps how many replicas of a consumer work in parallel — a replica
beyond it idles. Set it to at least the maximum replica count of the autoscaler (KEDA `maxReplicaCount`, ADR-016).
It applies to topics Wolverine creates; an existing topic keeps its partitions (change them with Kafka tools).

Domain events need no setup here: their handlers (`IDomainEventHandler<TEvent>`, Koto.Application) run inside the
commit of the unit of work and never travel through Wolverine (ADR-040).

## Publishing integration events

From a command handler, through the port; the event leaves with the commit or not at all:

```csharp
orders.Add(order);
await publisher.PublishAsync(new OrderPlacedV1(order.Id.Value) { OccurredAt = clock.GetUtcNow() }, ct);
return AppResult.Ok;   // TransactionBehavior commits: the order and the event, together
```

A scope without a unit of work that can carry the event (`AddKotoEFCore` / `AddKotoMarten`) gets an exception
instead of a message sent outside any transaction. When the integration event follows from a domain event, publish it
from an `IDomainEventHandler<TEvent>`: it runs in the same transaction, so the event leaves with the commit of the
command that raised the domain event.

Work after the commit that stays in the service (a letter, a cache entry) is an integration event the service consumes
itself. Its type stays out of the assemblies given to `PublishIntegrationEvents`: it goes to the local queue of its
consumer and never to Kafka, even with a `Topic` constant.

**Every integration event has a route.** Wolverine drops a published message without a route, without an error. So
once the host has started, every integration event in the assemblies the service names — given to
`UseKotoInProcessMessaging` / `UseKotoKafka` or to `AddKotoApplication` — must have a consumer in the service or a Kafka
topic, or the start stops and names the event. An event type from an assembly nobody named is caught by the unit of
work instead, when the command commits it. An event read from Kafka with `ListenToIntegrationEvent<T>` and no consumer of `T` in the
service stops the start as well.

## In-process handlers without Kafka

A worker whose handlers live in the same process calls `UseKotoInProcessMessaging` (next to
`UseKotoDurableOutbox`, or `AddKotoMarten`): handler discovery in the listed assemblies, durable local queues, correlation
and the same retry policy as Kafka consumers. `UseKotoKafka` calls it itself.

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(connectionString);
    opts.UseKotoInProcessMessaging(typeof(CreditOnTransferConsumer).Assembly);
});
```

**One road (ADR-042).** Only the Koto unit of work commits. So `UseKotoInProcessMessaging`:

- leaves Koto's command, query and domain event handlers out of Wolverine's discovery, even in the listed assemblies:
  they run through `ICqrsDispatcher` only (validation, transaction, logging); passing the application assembly is safe;
- stops the start, while Wolverine builds its handlers and before any listener runs, when a Wolverine handler takes
  storage — a `DbContext` or `IDbContextFactory<T>`, a Marten `IDocumentSession` or `IDocumentStore`, a connection or a
  data source (`NpgsqlDataSource`), `IUnitOfWork`, a repository or `IIntegrationEventPublisher` — directly or through a
  service it takes, or the container itself (`IServiceProvider`, `IServiceScopeFactory`). Every public method of the
  handler class counts — `Handle`, `Handles`, `Consume`, and the middleware methods `Before`, `Load`, `Validate`,
  `After`, `Finally` — and so do the middleware classes added with `opts.Policies.AddMiddleware`. Such a handler sends a
  command through `ICqrsDispatcher` instead (Wolverine resolves the dispatcher from the handler's scope);
- refuses the write itself. Every Wolverine handler of the service marks its flow, and a `KotoDbContext` or a Marten
  session of `AddKotoMarten` saved in that flow outside the transaction of a command throws
  `InvalidOperationException` before anything is written: "LedgerDb was saved while Wolverine handled AccountRequested,
  outside the transaction of a command…". The command the handler sends through `ICqrsDispatcher` saves as usual; a
  handler invoked with `IMessageBus.InvokeAsync` from inside a command is refused too: its save is not part of that
  command's transaction. By the
  same rule, whatever of Wolverine saves such a store in a handler's flow throws: `[Transactional]`,
  `AutoApplyTransactions`, a Wolverine `Saga` stored there (this follows from the rule and has no test of its own).

The start-up check is the early hint, the refusal at the write is the guard:

| What the Wolverine handler does | Start-up check | At the write |
|---|---|---|
| Takes storage by type: directly, through a service, a keyed service (`[FromKeyedServices]`), `IEnumerable<T>`, `Lazy<T>`, `Func<T>` | stops the start | — |
| Saves a `KotoDbContext` or a session of `AddKotoMarten` it reached through a registration with a factory (`AddScoped<IWriter>(sp => …)`) — in `Handle`, in a middleware, in `ToCommandAsync`, after its command | not seen | throws, nothing is written |
| Opens a session from an `IDocumentStore` a factory hid and saves it | not seen | throws, nothing is written |
| Behind a factory, writes with a `DbContext` that does not derive from `KotoDbContext`, a Marten store not added with `AddKotoMarten`, raw Npgsql or Dapper, `ExecuteUpdate` / `ExecuteDelete` / raw SQL, `IDocumentStore.BulkInsertAsync` and other store operations that bypass a session | not seen | not seen |
| Behind a factory, saves while a service it takes is being built (a constructor, the factory itself), in work it started and did not await, after it returned, or in work started with the `ExecutionContext` flow suppressed | not seen | not seen |
| Is a hand-written `MessageHandler<T>` the service adds itself (`opts.AddMessageHandler(...)`, `RegisterStickyMessageHandler(...)`), not a handler Wolverine builds code for | not checked | not marked: not seen |

The last three rows are what nobody checks: keep writes in command handlers.

## What goes on the wire

The body is the plain JSON of the contract — any stack can read the topic. Beside it:

| Kafka | Value |
|---|---|
| record key | `IIntegrationEvent.PartitionKey` — events with one key land on one partition and are consumed in order |
| header `correlation-id` | the current `CorrelationContext` (the request's `X-Correlation-ID`); the body has no such field |
| header `traceparent` | W3C trace context: the consumer's span continues the producer's trace |
| header `event-type` | full .NET type name of the contract |

Give an event of an aggregate its key, so one order's events never overtake each other:

```csharp
public sealed record OrderPlaced : IntegrationEvent
{
    public const string Topic = "orders.order-placed";
    public Guid OrderId { get; init; }

    protected override string? PartitionKey => OrderId.ToString();   // protected: not part of the JSON body
}
```

Without the override the event goes out without a key and has no order relative to other events.

## Implementing a consumer

The event becomes one command; the command does the work:

```csharp
public sealed class PaymentProcessedConsumer(
    ICqrsDispatcher dispatcher,
    IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PaymentProcessed>> logger)
    : IntegrationEventConsumerBase<PaymentProcessed>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(PaymentProcessed payment, CancellationToken ct) =>
        new(new MarkOrderPaidCommand(payment.OrderId));
}
```

**A call to another system.** When the event asks for something another system keeps (a hold in a wallet) and the
service stores the outcome, the call goes in `ToCommandAsync`, before the command and outside its transaction, with
the intent's id as the idempotency key; the command records the outcome:

```csharp
protected override async ValueTask<ICommandBase> ToCommandAsync(HoldRequested requested, CancellationToken ct)
{
    var hold = await wallet.HoldAsync(requested.ParticipationId, requested.Amount, ct);   // Idempotency-Key: the intent's id
    if (hold.IsSuccess) return new ConfirmHold(requested.ParticipationId);
    if (IsRefusal(hold.Errors)) return new RefuseHold(requested.ParticipationId, hold.FirstError.Code);
    throw new WalletUnknownException(requested.ParticipationId);   // a timeout, a 5xx: neither confirm nor refuse
}

// The wallet's own codes for "no". Anything else is unknown.
private static bool IsRefusal(IReadOnlyList<Error> errors) =>
    errors.Count > 0 && errors.All(e => e.Code is "wallet.account.insufficient-funds");
```

The claim is renewed while the call runs. A retry after a crash calls again, so the call must be idempotent. Nothing
in `ToCommandAsync` commits: a command sent from it instead of returned makes its commit throw, because the message of
a consumer commits once, with the mark "consumed". A client of `AddServiceHttpClient` can be a constructor parameter
of the consumer: `UseKotoInProcessMessaging` lets Wolverine resolve it from the container, whichever is registered first.

This consumer is only the fast path: by default its retries end in the dead letter queue after about two minutes, and an
outage may be longer (a service may discard such a message instead: [Default consumer retry
policy](#default-consumer-retry-policy)). What guarantees the outcome is a scheduled job (`BatchJobBase` of Koto.Scheduling) over the intents that
still wait in the database: it makes the same call with the same key and sends the same commands, and it applies the
deadline — the consumer does not. What the deadline does depends on what the other system gives the client: a hold is
refused at once and released later; an effect the client already has is first cancelled there, and only the confirmed
cancel returns your side; an effect that cannot be cancelled is asked about until it is known. The recipe for the three:
[sagas and outcomes](https://github.com/arigatory/Koto/blob/main/skills/koto/references/sagas-and-outcomes.md). Every
join of one meetup changes the meetup: 20 joins at once accept 36 of 100 with 5 attempts and refuse the rest with
`general.aggregate.conflict`; `LockAsync([meetupId])` as the first line of the join and of its confirmation makes it 100
of 100 — the joins wait for each other instead of repeating (measured, saga-probe).

**Names.** Wolverine finds a public class derived from `IntegrationEventConsumerBase<T>` or
`IntegrationCommandConsumerBase<T>` in the scanned assemblies whatever its name — `CreditOnTransfer` as well as
`PaymentProcessedConsumer`. A consumer that is not public is invisible to Wolverine, so it stops the start.

**Idempotency.** The key is `(consumer type, EventId)`: two consumers of one event in one service run independently.
Before the command the consumer **claims** the event atomically — of two parallel copies (two replicas after a
rebalance, a producer that published twice) exactly one runs. The other waits for its outcome (up to 15 s) and is
skipped as a duplicate, or does the work when the first copy failed and released the claim; a copy still blocked after
the wait is rescheduled for later, without an error in the log. The claim is renewed while `ToCommandAsync` and the
command run; a
copy with the same envelope id (a durable inbox recovered by another node) waits for a live claim too.

**One command and one commit per message.** While a consumer handles an event, the only commit in its flow is the first
successful attempt of the command `ToCommandAsync` returned: that commit carries the mark "consumed", so the work and the
mark are saved together or not at all. Every other commit of a unit of work throws `InvalidOperationException` before it
writes anything: a command sent from `ToCommandAsync` instead of returned, a pipeline behavior registered before
`AddTransactionBehavior()` that commits in a scope of its own (an audit row), a second command sent by a wrapper of
`ICqrsDispatcher`, the same command sent again after it committed. A consumer handled inline from `ToCommandAsync` throws
as well: a step of a message does not run inside another one. Put such a write into the command: a domain event handler
writes it in the command's transaction; what must survive a refusal is the command's outcome; a command that must follow
is the next message (an integration event of the command, whose consumer sends it). A task the command started without
awaiting it is not part of the message: its later commits carry no mark.

The mark "consumed" is written **in the transaction of the command `ToCommandAsync` returned**, right before it commits (through
`ICommitParticipant`, the same for EF Core and Marten): the work and the mark commit together, and a failed commit
leaves the event to Wolverine's retry. The store's table must be in the command's database. With the in-memory store
the mark follows the commit (at least once). The mark is never written before the commit.

A command that refuses is an answer: the event is marked consumed and the refusal logged at `Warning`, without a
retry. A refusal that means "too early" — the event came before its prerequisite — is not an answer yet: say so by
overriding `IsTooEarly(errors)`, and the event is retried by the policy below (dead letter queue after the last
attempt) without a mark. A command that gave up on write conflicts is retried the same way.

```csharp
protected override bool IsTooEarly(IReadOnlyList<Error> errors) => errors.Any(e => e is OrderNotFound);
```
 An exception releases the claim and goes to the retry policy below. The consumer's full type name is part of
the key: renaming or moving the class starts its deduplication over.

**Testing a consumer.** `HandleAsync(event, context, ct)` takes Wolverine's `IMessageContext`, so consumer code never
names `Wolverine.Envelope` (it would clash with `Koto.Application.Envelope` when both namespaces are imported). In a
unit test hand it a substitute:

```csharp
var context = Substitute.For<IMessageContext>();
context.Envelope.Returns(new global::Wolverine.Envelope(@event));
await consumer.HandleAsync(@event, context, ct);
```

**In-memory store.** `AddKotoWolverine` registers an in-memory store (bounded: `InMemoryStoreCapacity`, 100 000
entries). Its state is per process and lost on restart, so outside the `Development` environment a service whose
handlers deduplicate through `IProcessedMessageStore` refuses to start with it; a service that only publishes needs
no durable store. Register the durable store, or choose the in-memory one on purpose (a single-instance worker, a test
host):

```csharp
builder.Services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
```

**Logs and metrics.** Each message is logged at `Debug`, a skipped duplicate at `Information`, a refused command at
`Warning`. A failed attempt is logged by the consumer: a command that has not answered yet ("too early", or it gave up
on write conflicts) at `Warning` without a stack trace — routine, not an alert — and an exception once at `Error` with
it: with `AddLoggingBehavior()` the command's exception (a failed commit included) is the behavior's line and the
consumer adds only a `Debug` line; an exception outside the command (the claim, `ToCommandAsync`) is the consumer's.
Both lines of a failed attempt (2014, and 2015 under `AddLoggingBehavior`) say that the retry policy decides what
follows. Wolverine's own line for the attempt is `Debug`, and it logs the move to the dead letter queue at `Error`. EF Core
logs a database error other than a lost race itself. Trouble with the
deduplication state is `Warning` (a failed renewal or release) or `Error` (the mark could not be written). Metrics on
the `Koto` meter: `koto.messages.consumed` (by consumer, event type, outcome) and `koto.messages.duplicates`.

## Correlation

`CorrelationContext` (Koto.Application) is the one correlation id of the library. `UseKotoInProcessMessaging` (and so
`UseKotoKafka`) makes every handler
take it from the incoming envelope, and every outgoing message carry the id of the current flow — so a command sent or
an event published from an HTTP request carries that request's `X-Correlation-ID`. A handler invoked inline
(`IMessageBus.InvokeAsync`) keeps the caller's id.

## Default consumer retry policy

`UseKotoKafka` and `UseKotoInProcessMessaging` install one failure policy for consumers and in-process handlers
(without one Wolverine moves a message to the dead letter queue after its first exception):

1. inline retries after 200 ms → 1 s → 3 s — they absorb short races between topics ("the event this
   one depends on has not been consumed yet" is routine when a service subscribes to several topics);
2. scheduled retries after 10 s → 30 s → 60 s (with a durable inbox they survive a restart);
3. only then the dead letter queue.

A consumer does not throw to be retried: its command answers, and `IsTooEarly(errors)` says which refusal means "not
yet" (see [Implementing a consumer](#implementing-a-consumer)). The one exception a consumer throws on purpose is a saga
step with no command to return (the other system's answer is unknown): a scheduled job makes that step, and a rule of the
service discards the message (below). A hand-written Wolverine handler throws; a silent
`return` loses the message for good.

`OnException` in the examples below needs `using Wolverine.ErrorHandling;`, `HandlerChain` needs
`using Wolverine.Runtime.Handlers;`.

A handler that calls an outside system (SMTP, a cache) gives itself a longer tail with Wolverine's rule for one
handler; it is read before the policy above, the other handlers keep it:

```csharp
public static class LetterRequestedHandler
{
    public static void Configure(HandlerChain chain) =>
        chain.OnException<SmtpException>()
            .ScheduleRetry(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1))
            .Then.MoveToErrorQueue();

    public static Task Handle(LetterRequested letter, IMailer mailer, CancellationToken ct) => mailer.SendAsync(letter, ct);
}
```

A service-wide rule for an exception type wins over the policy above, wherever it is written — before or after
`UseKotoKafka` / `UseKotoInProcessMessaging`, or in `services.ConfigureWolverine(...)`: Koto adds its catch-all policy
last, when the Wolverine runtime starts. Wolverine takes the first rule that matches: the handler's own rule, then the
service-wide ones.

```csharp
opts.Policies.OnException<SmtpException>().MoveToErrorQueue();
```

A step that a scheduled job makes anyway is discarded, so an outage leaves no dead letters (the
[saga recipe](https://github.com/arigatory/Koto/blob/main/skills/koto/references/sagas-and-outcomes.md)):

```csharp
opts.Policies.OnException<PartnerDidNotAnswerException>().Discard();
```

What ends in the dead letter queue stays in the message store (Postgres) until it is replayed: in code,
`IMessageStore.DeadLetters` — `QueryAsync(new DeadLetterEnvelopeQuery(TimeRange.AllTime()))`, then
`ReplayMatchingAsync(query)`; from the command line of the service, `dotnet run -- storage replay` (Program.cs ends
with `return await app.RunJasperFxCommands(args);`). A replayed message runs the handler again.

**After a crash.** A message a dead node had taken stays in the store; in Wolverine's default mode (`Balanced`) another
node, or the restarted one, takes it over only once the dead node is declared stale (see the Koto.Messaging.Wolverine.Postgres
README, "When a node dies"). A service with one replica sets `opts.Durability.Mode = DurabilityMode.Solo`: the node takes
everything over at start. During a deployment with overlap two Solo nodes run together for a while, so a message may be
handled twice — Koto's consumers skip the copy by their claim and mark, a plain Wolverine handler must be idempotent.
With several replicas lower `opts.Durability.StaleNodeTimeout` only with care: a small value ejects a node that merely
paused.

After a crash a redelivered message waits for the claim of the dead copy: 29 s in Solo, measured (a crash before the
consumer took the event: 5 s; in Balanced the node's messages move after `StaleNodeTimeout`: 64–81 s). A message whose
command had committed is skipped without calling `ToCommandAsync`.

## Upgrading from 0.5.0-preview.9

- `UseKotoKafka(kafka, group, assemblies)` → `UseKotoKafka(kafka, group, partitions: n, assemblies)`.
- `IProcessedMessageStore`: `IsProcessedAsync` / `MarkAsProcessedAsync` → `TryClaimAsync` / `CompleteAsync` /
  `ReleaseAsync`, keyed by `(consumer, messageId)`.
- `IntegrationEventConsumerBase<T>.HandleAsync(event, ct)` → `HandleAsync(event, context, ct)` (Wolverine passes its
  `IMessageContext`); the same for `IntegrationCommandConsumerBase<T>`.
- `IProcessedMessageStore` methods take the `holder` of the claim (the envelope id) and gained `RenewAsync`,
  `TryCompleteInTransactionAsync` and `ClaimTimeout`.
- `IIntegrationEvent.CorrelationId` is gone: the correlation travels in the `correlation-id` header.
- `Koto.Messaging.Wolverine.Middleware.CorrelationContext` is gone: use `Koto.Application.CorrelationContext.Current`.
  `CorrelationIdMiddleware` is static: `opts.Policies.AddMiddleware(typeof(CorrelationIdMiddleware))`.
- Outside `Development` the in-memory store stops the host: register `AddPostgresProcessedMessageStore` or set
  `AllowInMemoryProcessedMessageStore = true`.
- `IIntegrationEventPublisher` sends with the commit of the unit of work (a scope without one throws); a Wolverine
  handler without a database returns the event as a cascading message. `IntegrationEvent.OccurredAt` is required.
- `UseKotoKafka` turns on durable local queues: the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- Domain events no longer travel through Wolverine: `DomainEventTranslator<,>`, `DomainEventHandler<TEvent>` and the
  domain event JSON settings are gone; write an `IDomainEventHandler<TEvent>` (Koto.Application), ADR-040.
- `IntegrationEventConsumerBase<T>`: `ConsumeAsync` → `ToCommandAsync(event, ct)` returning
  `ValueTask<ICommandBase>` (a call to another system goes there, before the command), the constructor takes
  `ICqrsDispatcher`; the mark is written in the command's transaction, and a commit inside `ToCommandAsync` throws. `IProcessedMessageStore.TransactionOf` and `MessageInProgressException` are gone.
- A Wolverine handler that takes storage stops the start; Koto handlers are not Wolverine handlers (ADR-042). The check
  reads keyed registrations, `IEnumerable<T>`, `Lazy<T>` and `Func<T>` too.
- A `KotoDbContext` or a Marten session saved in a handler's flow outside a command throws at the save.
- One command and one commit per consumed message: any other commit in the consumer's flow throws.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).
