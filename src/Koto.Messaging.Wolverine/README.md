# Koto.Messaging.Wolverine

Wolverine + Kafka implementation of Koto messaging abstractions.

## What's included

| Type | Purpose |
|---|---|
| `WolverineIntegrationEventPublisher` | `IIntegrationEventPublisher` → `IMessageBus.PublishAsync` |
| `WolverineIntegrationCommandDispatcher` | `IIntegrationCommandDispatcher` → fire-and-forget + request/reply |
| `IntegrationEventConsumerBase<TEvent>` | Idempotent Kafka consumer base with DLQ routing |
| `IntegrationCommandConsumerBase<TCommand>` | Kafka command consumer base with structured logging |
| `CorrelationIdMiddleware` | Propagates Wolverine `Envelope.CorrelationId` via `CorrelationContext` |
| `IdempotencyMiddleware` | Policy-level deduplication (alternative to the consumer base check) |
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

    // Auto-dispatch domain events from EF Core aggregates to the outbox
    opts.PublishDomainEventsFromEntityFrameworkCore<IHasDomainEvents, IDomainEvent>(
        e => e.DomainEvents);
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
