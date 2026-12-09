# Koto.Messaging.Wolverine

Wolverine + Kafka implementation of Koto messaging abstractions.

## What's included

| Type | Purpose |
|---|---|
| `UseKotoKafka` / `PublishIntegrationEvents` / `ListenToIntegrationEvent<T>` | Convention bootstrap: transport, partitions, consumer group, routing by `Topic`, correlation, retry policy |
| `WolverineIntegrationEventPublisher` | `IIntegrationEventPublisher` → `IMessageBus.PublishAsync` |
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

## What goes on the wire

The body is the plain JSON of the contract — any stack can read the topic. Beside it:

| Kafka | Value |
|---|---|
| record key | `IIntegrationEvent.PartitionKey` — events with one key land on one partition and are consumed in order |
| header `correlation-id` | `event.CorrelationId`, otherwise the current `CorrelationContext` (the request's `X-Correlation-ID`) |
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
rebalance, a producer that published twice) exactly one runs; the other throws `MessageInProgressException` and is
retried by the policy below, by which time the first copy has either finished (the retry is skipped) or failed and
released the claim (the retry does the work). The guarantee stays at-least-once: if the process dies between the work
and the completion, the claim expires after `IdempotencyClaimTimeout` (1 minute) and the event is processed again.
Work that must happen exactly once needs a business key with a unique constraint in the consumer's own storage.

The consumer's full type name is part of the key: renaming or moving the class starts its deduplication over.

**In-memory store.** `AddKotoWolverine` registers an in-memory store (bounded: `InMemoryStoreCapacity`, 100 000
entries). Its state is per process and lost on restart, so outside the `Development` environment the host refuses to
start with it. Register the durable store, or choose the in-memory one on purpose (a single-instance worker, a test host):

```csharp
builder.Services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
```

**Logs and metrics.** Each message is logged at `Debug`; a skipped duplicate and a copy in progress at `Information`;
a failed attempt at `Warning` (Wolverine logs the move to the dead letter queue). Metrics on the `Koto` meter:
`koto.messages.consumed` (by consumer, event type, outcome) and `koto.messages.duplicates`.

## Correlation

`CorrelationContext` (Koto.Application) is the one correlation id of the library. `UseKotoKafka` makes every handler
take it from the incoming envelope, and every outgoing message carry the id of the current flow — so a command sent or
an event published from an HTTP request carries that request's `X-Correlation-ID`. A handler invoked inline
(`IMessageBus.InvokeAsync`) keeps the caller's id.

## Default consumer retry policy

`UseKotoKafka` installs a default failure policy for consumers (without one Wolverine moves a message
to the dead letter queue after its first exception):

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
- `IntegrationEventConsumerBase<T>.HandleAsync(event, ct)` → `HandleAsync(event, envelope, ct)` (Wolverine passes the envelope).
- `Koto.Messaging.Wolverine.Middleware.CorrelationContext` is gone: use `Koto.Application.CorrelationContext.Current`.
  `CorrelationIdMiddleware` is static: `opts.Policies.AddMiddleware(typeof(CorrelationIdMiddleware))`.
- Outside `Development` the in-memory store stops the host: register `AddPostgresProcessedMessageStore` or set
  `AllowInMemoryProcessedMessageStore = true`.
