using System.Reflection;
using System.Text.Json;
using Koto.Application;
using Confluent.Kafka;
using Koto.Messaging.Wolverine.Kafka;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Envelope = Wolverine.Envelope;
using Wolverine.Kafka;

namespace Koto.Messaging.Wolverine;

/// <summary>One-line Wolverine setup following Koto conventions.</summary>
public static class WolverineOptionsExtensions
{
    /// <summary>
    /// JSON settings for bus contracts (web casing — the same as in the HTTP API). A new instance on every call:
    /// Wolverine adds to the settings it is given and freezes them, so endpoints must not share one.
    /// </summary>
    public static JsonSerializerOptions ContractJson() => new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Subscribes to an integration event by convention: the topic comes from <c>T.Topic</c>,
    /// the payload is plain JSON (see <see cref="PublishIntegrationEvents"/>), processing is inline.
    /// The <c>correlation-id</c> and <c>traceparent</c> headers become the envelope's correlation id and trace
    /// parent: the consumer sees the producer's correlation in <see cref="CorrelationContext"/>, and its span
    /// continues the producer's trace. An event read without a consumer in the service stops the start.
    /// </summary>
    public static WolverineOptions ListenToIntegrationEvent<T>(this WolverineOptions options)
        where T : IIntegrationEvent
    {
        options.ListenToKafkaTopic(IntegrationEventTopics.For<T>())
            .ReceiveRawJson<T>(ContractJson())
            .UseInterop((_, topic) => new IntegrationEventKafkaMapper(topic))
            .ProcessInline();
        // A listened event without a consumer stops the start (MessageRoutesCheck).
        Consuming.MessageRoutesCheck.Listened(options.Services).Add(typeof(T));
        return options;
    }

    /// <summary>
    /// Kafka transport with topic auto-creation (<paramref name="partitions"/> partitions per created topic),
    /// an explicit consumer group for the service, correlation on every handler, and handler discovery in the listed assemblies
    /// (Wolverine itself scans only the entry assembly; a hand-written handler class is named <c>*Handler</c>/<c>*Consumer</c>,
    /// a class derived from a Koto consumer base is found whatever its name).
    /// <para>
    /// The consumer group is REQUIRED and must be unique per service (convention:
    /// the service name): without it two services can end up in the same group with different
    /// subscriptions — Kafka stops assigning partitions and events are silently not delivered
    /// (this shows up in multi-host tests, where the entry assembly is shared).
    /// <c>AutoOffsetReset.Earliest</c> — a new service reads what was published before it started.
    /// </para>
    /// <para>
    /// The number of partitions is REQUIRED as well: it caps how many replicas of a consumer work in parallel
    /// (a replica beyond the partition count idles), so it must be at least the maximum replica count of the
    /// autoscaler (ADR-016). It applies only to topics Wolverine creates; existing topics keep theirs.
    /// </para>
    /// </summary>
    /// <param name="options">The Wolverine options.</param>
    /// <param name="kafkaConnectionString">Kafka bootstrap servers.</param>
    /// <param name="consumerGroup">The service's unique consumer group (usually its name).</param>
    /// <param name="partitions">Partitions of every topic Wolverine creates; at least the maximum number of consumer replicas.</param>
    /// <param name="handlerAssemblies">Additional assemblies with handlers (Application etc.).</param>
    public static WolverineOptions UseKotoKafka(
        this WolverineOptions options,
        string kafkaConnectionString,
        string consumerGroup,
        int partitions,
        params Assembly[] handlerAssemblies)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kafkaConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        ArgumentOutOfRangeException.ThrowIfLessThan(partitions, 1);

        options.UseKafka(kafkaConnectionString)
            .ConfigureConsumers(consumer =>
            {
                consumer.GroupId = consumerGroup;
                consumer.AutoOffsetReset = AutoOffsetReset.Earliest;
            })
            .AutoProvision();
        options.Policies.Add(new TopicPartitionsPolicy(partitions));

        // Handler discovery, durable local queues, correlation and the retry policy: the same for Kafka consumers
        // and in-process handlers (ADR-030).
        options.UseKotoInProcessMessaging(handlerAssemblies);

        return options;
    }

    /// <summary>
    /// Convention-based routing of outgoing integration events: every non-abstract
    /// <see cref="IIntegrationEvent"/> from the listed assemblies is published to the Kafka topic
    /// taken from its <c>public const string Topic</c> constant. A type without the constant
    /// fails at startup (instead of becoming a silently undelivered event).
    /// </summary>
    /// <param name="options">The Wolverine options.</param>
    /// <param name="contractAssemblies">Contract assemblies (usually the Contracts.* projects).</param>
    public static WolverineOptions PublishIntegrationEvents(
        this WolverineOptions options,
        params Assembly[] contractAssemblies)
    {
        var publishMethod = typeof(WolverineOptions).GetMethods()
            .Single(m => m.Name == nameof(WolverineOptions.PublishMessage)
                && m.IsGenericMethodDefinition
                && m.GetParameters().Length == 0);

        foreach (var assembly in contractAssemblies)
        {
            foreach (var eventType in assembly.GetTypes())
            {
                if (eventType.IsAbstract || !typeof(IIntegrationEvent).IsAssignableFrom(eventType))
                    continue;

                var topic = IntegrationEventTopics.For(eventType);

                // Startup-only reflection (the "no reflection on hot paths" convention is not violated).
                var expression = publishMethod.MakeGenericMethod(eventType).Invoke(options, null)!;
                var toKafkaTopic = typeof(KafkaTransportExtensions).GetMethod(
                    nameof(KafkaTransportExtensions.ToKafkaTopic))!;
                var subscriber = (KafkaSubscriberConfiguration)toKafkaTopic.Invoke(null, [expression, topic])!;

                // Schema-transparent bus: the body is plain JSON of the contract, readable by any tool/stack
                // (type ↔ topic 1:1). Key and tracing ride beside it: the record key and three headers.
                subscriber
                    .PublishRawJson(ContractJson())
                    .UseInterop((_, endpoint) => new IntegrationEventKafkaMapper(endpoint))
                    .CustomizeOutgoing(StampIntegrationEvent);
            }
        }

        return options;
    }

    // Runs when the event is routed (inside the request or the handler, before the outbox stores the envelope).
    private static void StampIntegrationEvent(Envelope envelope)
    {
        if (envelope.Message is not IIntegrationEvent integrationEvent)
            return;

        envelope.PartitionKey = integrationEvent.PartitionKey;
        if (CorrelationContext.Current is { } correlationId)
            envelope.CorrelationId = correlationId;
    }

    /// <summary>Sets the partition count of every Kafka topic Wolverine creates; a topic's own <c>Specification(...)</c> still wins.</summary>
    private sealed class TopicPartitionsPolicy(int partitions) : IEndpointPolicy
    {
        public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
        {
            if (endpoint is KafkaTopic topic)
                topic.Specification.NumPartitions = partitions;
        }
    }
}
