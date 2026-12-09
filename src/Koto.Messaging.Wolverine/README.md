# Koto.Messaging.Wolverine

Wolverine + Kafka implementation of Koto messaging abstractions.

## What's included

| Type | Purpose |
|---|---|
| `WolverineIntegrationEventPublisher` | `IIntegrationEventPublisher` → the outbox of the current unit of work: sent with the commit, dropped by a rollback |
| `DomainEventTranslator<TDomainEvent, TIntegrationEvent>` | Domain event → integration event, with an event id derived from the domain event (a rerun publishes an equal event) |
| `UseKotoInProcessMessaging` | In-process handlers: discovery, durable local queues, correlation, the Koto retry policy |
| `WolverineIntegrationCommandDispatcher` | `IIntegrationCommandDispatcher` → fire-and-forget + request/reply |
| `IntegrationEventConsumerBase<TEvent>` | Idempotent Kafka consumer base with DLQ routing |
| `IntegrationCommandConsumerBase<TCommand>` | Kafka command consumer base with structured logging |
| `CorrelationIdMiddleware` | Propagates Wolverine `Envelope.CorrelationId` via `CorrelationContext` |
| `IProcessedMessageStore` | Idempotency store abstraction (in-memory default; install [Koto.Messaging.Wolverine.Postgres](https://www.nuget.org/packages/Koto.Messaging.Wolverine.Postgres) for a durable PostgreSQL store in production) |

## Setup

```csharp
// Program.cs
builder.Services.AddKotoWolverine(opts =>
{
    opts.RequestReplyTimeout = TimeSpan.FromSeconds(10);
    opts.IdempotencyWindow = TimeSpan.FromHours(24);
});

builder.Host.UseWolverine(opts =>
{
    opts.UseKafka("localhost:9092").AutoProvision();

    // Route outbound events to topics
    opts.PublishMessage<OrderPlacedEvent>().ToKafkaTopic("orders.order-placed");

    // Listen for inbound events
    opts.ListenToKafkaTopic("payments.payment-processed").ProcessInline();

    // Propagate correlation IDs on every handler
    opts.Policies.AddMiddleware<CorrelationIdMiddleware>();
});
```

Domain events need no setup here: `IUnitOfWork.CommitAsync` puts them into the outbox (see
[Koto.Messaging.Wolverine.Postgres](https://www.nuget.org/packages/Koto.Messaging.Wolverine.Postgres)). Do not add
Wolverine's `PublishDomainEventsFromEntityFrameworkCore`: on top of the unit of work it delivers every event twice.

## Publishing integration events

From a command handler, through the port; the event leaves with the commit or not at all:

```csharp
orders.Add(order);
await publisher.PublishAsync(new OrderPlacedV1(order.Id.Value), ct);
return Result.Ok;   // TransactionBehavior commits: the order and the event, together
```

A scope without a unit of work that can carry the event (`AddKotoEFCore` / `AddKotoMarten`) gets an exception
instead of a message sent outside any transaction. When the integration event follows from a domain event, write a
translator instead; Wolverine finds it whatever its name:

```csharp
public sealed class OrderPlacedTranslator : DomainEventTranslator<OrderPlaced, OrderPlacedV1>
{
    protected override OrderPlacedV1 Translate(OrderPlaced placed) => new(placed.OrderId.Value);
}
```

If the translator runs again for the same domain event (a retry, a node that died before acknowledging), the
integration event gets the same `EventId` and `OccurredAt`, so the receiver's deduplication drops the copy.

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

## Kafka topic naming convention

- Event topics: `{service}.{event-type}` → `orders.order-placed`
- Consumer groups: `{consuming-service}.{event-type}-consumer`

## Implementing a consumer

```csharp
public sealed class PaymentProcessedConsumer
    : IntegrationEventConsumerBase<PaymentProcessedEvent>
{
    public PaymentProcessedConsumer(
        IProcessedMessageStore store,
        ILogger<IntegrationEventConsumerBase<PaymentProcessedEvent>> logger)
        : base(store, logger) { }

    protected override async Task ConsumeAsync(PaymentProcessedEvent @event, CancellationToken ct)
    {
        // domain logic here
    }
}
```

## Production idempotency store

Replace `InMemoryProcessedMessageStore` with the durable PostgreSQL store from
[Koto.Messaging.Wolverine.Postgres](https://www.nuget.org/packages/Koto.Messaging.Wolverine.Postgres):

```csharp
builder.Services.AddPostgresProcessedMessageStore(connectionString);
```

## Convention bootstrap

```csharp
builder.Host.UseWolverine(opts =>
{
    // transport + AutoProvision + explicit consumer group + correlation + discovery + retry policy
    opts.UseKotoKafka(kafkaConnectionString, "my-service", typeof(SomeHandler).Assembly)
        .PublishIntegrationEvents(typeof(OrderPlacedV1).Assembly);          // route by `public const string Topic`
    // + opts.UseKotoDurableOutbox(pgConnectionString) from Koto.Messaging.Wolverine.Postgres
});
```

Every `IIntegrationEvent` of the contract assembly declares `public const string Topic = "service.event-name";`. A type without the constant stops the application at start — better than events lost in silence.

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
