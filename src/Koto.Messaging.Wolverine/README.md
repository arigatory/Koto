# Koto.Messaging.Wolverine

Wolverine + Kafka implementation of Koto messaging abstractions.

## What's included

| Type | Purpose |
|---|---|
| `UseKotoKafka` / `PublishIntegrationEvents` / `ListenToIntegrationEvent<T>` | Convention bootstrap: transport, partitions, consumer group, routing by `Topic`, correlation, retry policy |
| `WolverineIntegrationEventPublisher` | `IIntegrationEventPublisher` → the outbox of the current unit of work: sent with the commit, dropped by a rollback |
| `DomainEventTranslator<TDomainEvent, TIntegrationEvent>` | Domain event → integration event, with an event id derived from the domain event (a rerun publishes an equal event) |
| `DomainEventHandler<TEvent>` | A rule over two aggregates: the event → a command through the dispatcher, handled once per `(handler, EventId)`, a refusal → a compensating command |
| `UseKotoInProcessMessaging` | In-process handlers: discovery, durable local queues, correlation, the Koto retry policy, value objects in events, startup checks |
| `WolverineIntegrationCommandDispatcher` | `IIntegrationCommandDispatcher` → fire-and-forget + request/reply |
| `IntegrationEventConsumerBase<TEvent>` | Idempotent consumer base: claim per `(consumer, EventId)`, correlation from the envelope, DLQ via re-throw |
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

Domain events need no setup here: `IUnitOfWork.CommitAsync` puts them into the outbox (see
[Koto.Messaging.Wolverine.Postgres](https://www.nuget.org/packages/Koto.Messaging.Wolverine.Postgres)). Do not add
Wolverine's `PublishDomainEventsFromEntityFrameworkCore`: on top of the unit of work it delivers every event twice.

## Publishing integration events

From a command handler, through the port; the event leaves with the commit or not at all:

```csharp
orders.Add(order);
await publisher.PublishAsync(new OrderPlacedV1(order.Id.Value) { OccurredAt = clock.GetUtcNow() }, ct);
return AppResult.Ok;   // TransactionBehavior commits: the order and the event, together
```

A scope without a unit of work that can carry the event (`AddKotoEFCore` / `AddKotoMarten`) gets an exception
instead of a message sent outside any transaction. When the integration event follows from a domain event, write a
translator instead; Wolverine finds it whatever its name:

```csharp
public sealed class OrderPlacedTranslator : DomainEventTranslator<OrderPlaced, OrderPlacedV1>
{
    protected override OrderPlacedV1 Translate(OrderPlaced placed) =>
        new(placed.OrderId.Value) { OccurredAt = placed.PlacedAt };   // the time is data of the domain event
}
```

If the translator runs again for the same domain event (a retry, a node that died before acknowledging), the
integration event gets the same `EventId` (derived from the domain event's) and the same `OccurredAt` (taken from its
data), so the receiver's deduplication drops the copy. Do not set `EventId` yourself.

## In-process handlers without Kafka

A worker whose handlers live in the same process calls `UseKotoInProcessMessaging` (next to
`UseKotoDurableOutbox`, or `AddKotoMarten`): handler discovery in the listed assemblies, durable local queues, correlation
and the same retry policy as Kafka consumers. `UseKotoKafka` calls it itself.

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(connectionString);
    opts.UseKotoInProcessMessaging(typeof(PointsTransferredTranslator).Assembly);
});
```

Besides that, `UseKotoInProcessMessaging`:

- lets a Wolverine handler take `ICqrsDispatcher` and `IIntegrationEventPublisher` (Wolverine 6 refuses service location
  by default, and the handler failed on its first message);
- configures Wolverine's JSON so that a domain event carrying a value object with a private constructor and a factory
  comes back from the durable queue (after a restart, for a delayed retry) instead of going to the dead letter queue.
  Check the whole domain with one test: `DomainEvents.ShouldSurviveTheQueue(typeof(Account).Assembly)` (`Koto.Testing`).
  Replacing the serializer (`UseSystemTextJsonForSerialization` after this call) switches that off;
- once the host has started, stops it when a handler of a domain event takes a repository, `IUnitOfWork` or a
  `DbContext` and commits nothing (no `AutoApplyTransactions()`, no `[Transactional]`, no `CommitAsync`): such a handler
  lost its change without a word.

## A rule over two aggregates

Aggregate A changes and raises an event; aggregate B changes in reaction, in its own transaction. Write the reaction as a
`DomainEventHandler<TEvent>`: which command follows, and which command undoes A's change when B refuses.

```csharp
public sealed class CreditTheRecipient : DomainEventHandler<PointsSent>
{
    protected override ICommand Then(PointsSent sent) =>
        new ReceivePoints(sent.TransferId, sent.To, sent.Points);

    protected override ICommand? IfRefused(PointsSent sent, IReadOnlyList<EnrichedError> errors) =>
        new ReturnPoints(sent.TransferId, sent.From, sent.Points);
}
```

No constructor, no naming convention: Wolverine finds the class in the assemblies given to `UseKotoInProcessMessaging`.
For each event the base class

1. claims `(handler, EventId)` in `IProcessedMessageStore` — the store consumers use: a copy the handler has already
   handled (a restart, a node that died before acknowledging) is skipped, a parallel copy is retried later;
2. sends `Then(...)` through `ICqrsDispatcher`: validation, the unit of work, the commit, the repeat after a write conflict;
3. when the command is refused, sends `IfRefused(...)` — the compensation — through the same pipeline;
4. completes the claim. A refusal without a compensation, a refused compensation and a command that kept losing write
   conflicts throw `DomainEventRefusedException`: Wolverine retries the event and moves it to the dead letter queue after
   the last attempt.

The commands are ordinary commands of the application layer; B's command needs no idempotency of its own. The claim
belongs to the envelope being handled and is renewed while the reaction runs. With EF Core and
`AddPostgresProcessedMessageStore` on the same database the mark "handled" is written in the transaction of the
reaction's command (the base class sends it as one internal command, `DomainEventReaction`, which the transaction
behavior wraps): the change of B and the mark commit together, so a crash between them cannot repeat the reaction.
Without such a transaction (Marten, the in-memory store, a store in another database) the mark follows the commit, and a
process that dies in between leaves a claim that expires (`IdempotencyClaimTimeout`): the event is handled again.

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

```csharp
public sealed class PaymentProcessedConsumer(
    IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PaymentProcessed>> logger)
    : IntegrationEventConsumerBase<PaymentProcessed>(store, logger)
{
    protected override async Task ConsumeAsync(PaymentProcessed @event, CancellationToken ct)
    {
        // domain logic here; throw to retry
    }
}
```

**Idempotency.** The key is `(consumer type, EventId)`: two consumers of one event in one service run independently.
Before `ConsumeAsync` the consumer **claims** the event atomically — of two parallel copies (two replicas after a
rebalance, a producer that published twice) exactly one runs. The other waits for its outcome (up to 15 s): when the
first copy finishes, the second is skipped as a duplicate; when it fails and releases the claim, the second does the
work. Only a copy that is still blocked after the wait throws `MessageInProgressException` and goes to the retry policy
below. The claim is renewed while `ConsumeAsync` runs, so a consumer slower than `IdempotencyClaimTimeout` keeps it.

How the event is marked processed depends on where the work commits:

| The consumer's work | Marked processed | Guarantee |
|---|---|---|
| changes aggregates and Wolverine commits them: `opts.Policies.AutoApplyTransactions()` or `[Transactional]`, EF Core, `AddPostgresProcessedMessageStore` on the same database | in Wolverine's transaction, with the work | exactly once for the database: a failed commit leaves the event to the retry |
| sends a command through `ICqrsDispatcher`, calls another service, uses Marten, or the store is in memory | after `ConsumeAsync` returns | at least once: a crash between the two runs the work again after `IdempotencyClaimTimeout` |

Work on the second row that must happen exactly once needs a business key with a unique constraint in the consumer's own
storage. The next attempt of the same copy (Wolverine retries a copy one attempt after another) takes its unfinished
claim over at once. A mark that cannot be written after the work is retried three times and then logged as an error:
the work is not run again for it.

The consumer's full type name is part of the key: renaming or moving the class starts its deduplication over.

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

**Logs and metrics.** Each message is logged at `Debug`, a skipped duplicate at `Information`. A failed attempt of the
consumer is logged once, by Wolverine, which retries it and moves it to the dead letter queue. Trouble with the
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
   one depends on has not been consumed yet" is routine when a service subscribes to several topics;
   the consumer simply throws);
2. scheduled retries after 10 s → 30 s → 60 s (with a durable inbox they survive a restart);
3. only then the dead letter queue.

A more specific policy of the service (`opts.Policies.OnException<MyException>()...`) takes priority over
this default. The pattern for a consumer: when something the event depends on is not there yet, throw,
so that the retry happens; a silent `return` loses the data for good.

## Upgrading from 0.5.0-preview.9

- `UseKotoKafka(kafka, group, assemblies)` → `UseKotoKafka(kafka, group, partitions: n, assemblies)`.
- `IProcessedMessageStore`: `IsProcessedAsync` / `MarkAsProcessedAsync` → `TryClaimAsync` / `CompleteAsync` /
  `ReleaseAsync`, keyed by `(consumer, messageId)`.
- `IntegrationEventConsumerBase<T>.HandleAsync(event, ct)` → `HandleAsync(event, context, ct)` (Wolverine passes its
  `IMessageContext`); the same for `IntegrationCommandConsumerBase<T>`.
- `IProcessedMessageStore` methods take the `holder` of the claim (the envelope id) and gained `RenewAsync`,
  `TransactionOf`, `TryCompleteInTransactionAsync` and `ClaimTimeout`.
- `IIntegrationEvent.CorrelationId` is gone: the correlation travels in the `correlation-id` header.
- `Koto.Messaging.Wolverine.Middleware.CorrelationContext` is gone: use `Koto.Application.CorrelationContext.Current`.
  `CorrelationIdMiddleware` is static: `opts.Policies.AddMiddleware(typeof(CorrelationIdMiddleware))`.
- Outside `Development` the in-memory store stops the host: register `AddPostgresProcessedMessageStore` or set
  `AllowInMemoryProcessedMessageStore = true`.
- `IIntegrationEventPublisher` sends with the commit of the unit of work (a scope without one throws); a Wolverine
  handler without a database returns the event as a cascading message. `IntegrationEvent.OccurredAt` is required.
- `UseKotoKafka` turns on durable local queues: the service needs `UseKotoDurableOutbox` or `AddKotoMarten`.
- Domain event → integration event: `DomainEventTranslator<,>` (any name; the old advice to name it `*Handler` is gone).

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).
