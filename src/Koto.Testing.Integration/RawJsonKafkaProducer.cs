using System.Text.Json;
using Confluent.Kafka;
using Koto.Application;

namespace Koto.Testing.Integration;

/// <summary>
/// Test producer for the schema-transparent bus: publishes plain web-cased JSON
/// (like <c>PublishIntegrationEvents</c> in production); the topic comes from the contract's
/// <c>Topic</c> constant. Simulates both "real" events and redelivery.
/// </summary>
public sealed class RawJsonKafkaProducer(string bootstrapServers) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IProducer<Null, string> _producer = new ProducerBuilder<Null, string>(
        new ProducerConfig { BootstrapServers = bootstrapServers }).Build();

    /// <summary>Publishes the event to the topic from its <c>Topic</c> constant.</summary>
    public Task PublishAsync<T>(T @event, CancellationToken ct = default)
        where T : IIntegrationEvent =>
        PublishAsync(IntegrationEventTopics.For<T>(), @event, ct);

    /// <summary>Publishes the payload to an explicitly given topic (for negative scenarios).</summary>
    public async Task PublishAsync<T>(string topic, T @event, CancellationToken ct = default)
    {
        await _producer.ProduceAsync(topic, new Message<Null, string>
        {
            Value = JsonSerializer.Serialize(@event, Json),
        }, ct).ConfigureAwait(false);
        _producer.Flush(TimeSpan.FromSeconds(10));
    }

    /// <inheritdoc />
    public void Dispose() => _producer.Dispose();
}
