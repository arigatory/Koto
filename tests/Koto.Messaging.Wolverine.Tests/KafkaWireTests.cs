using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Confluent.Kafka;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Testcontainers.Kafka;
using ParcelContracts;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Tests.Kafka;

public sealed record ShipParcel(Guid ParcelId);

public static class ShipParcelHandler
{
    // No database here, so no unit of work for IIntegrationEventPublisher: the event leaves as a cascading message.
    public static ParcelShipped Handle(ShipParcel command) =>
        new() { ParcelId = command.ParcelId, OccurredAt = DateTimeOffset.UnixEpoch };
}

public sealed record RecordShipment(Guid ParcelId) : ICommand;

/// <summary>The command of the consumer: it sees the correlation and the trace of the producer.</summary>
public sealed class RecordShipmentHandler(KafkaWireTests.Seen seen) : ICommandHandler<RecordShipment>
{
    public Task<AppResult> HandleAsync(RecordShipment command, CancellationToken ct = default)
    {
        seen.Received[command.ParcelId] = (CorrelationContext.Current, Activity.Current?.TraceId.ToHexString());
        return Task.FromResult(AppResult.Ok);
    }
}

public sealed class ParcelShippedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelShipped>> logger)
    : IntegrationEventConsumerBase<ParcelShipped>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(ParcelShipped @event, CancellationToken ct) => new(new RecordShipment(@event.ParcelId));
}

// runtime I10, I11: no key, no headers on the wire; auto-created topics had one partition.
public sealed class KafkaWireTests : IAsyncLifetime
{
    public sealed class Seen
    {
        public ConcurrentDictionary<Guid, (string? CorrelationId, string? TraceId)> Received { get; } = new();
    }

    private const int Partitions = 3;
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.1").Build();
    private readonly ActivityListener _tracing = new()
    {
        ShouldListenTo = s => s.Name is "Wolverine" or KotoDiagnostics.Name or "tests",
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };
    private readonly Seen _seen = new();
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        ActivitySource.AddActivityListener(_tracing);
        await _kafka.StartAsync();

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddKotoWolverine();
        builder.Services.AddSingleton(_seen);
        builder.Services.AddKotoApplication(o => o.ValidateHandlers = false);
        builder.Services.AddTransient<ICommandHandler<RecordShipment>, RecordShipmentHandler>();
        builder.UseWolverine(o =>
        {
            o.UseKotoKafka(_kafka.GetBootstrapAddress(), "kafka-wire-tests", partitions: Partitions);
            o.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(ShipParcelHandler))
                .IncludeType(typeof(ParcelShippedConsumer));
            o.PublishIntegrationEvents(typeof(ParcelShipped).Assembly);
            o.ListenToIntegrationEvent<ParcelShipped>();
        });
        _host = builder.Build();
        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _kafka.DisposeAsync();
        _tracing.Dispose();
    }

    private ConsumeResult<string?, byte[]> ReadOne(string topic, Func<ConsumeResult<string?, byte[]>, bool> match)
    {
        using var consumer = new ConsumerBuilder<string?, byte[]>(new ConsumerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            GroupId = "raw-reader-" + Guid.NewGuid(),
            AutoOffsetReset = AutoOffsetReset.Earliest,
        }).Build();
        consumer.Subscribe(topic);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var record = consumer.Consume(TimeSpan.FromSeconds(1));
            if (record is not null && match(record))
                return record;
        }

        throw new TimeoutException($"No matching record on {topic}");
    }

    private IMessageBus Bus() => _host.Services.CreateScope().ServiceProvider.GetRequiredService<IMessageBus>();

    private static string? Header(ConsumeResult<string?, byte[]> record, string key) =>
        record.Message.Headers.TryGetLastBytes(key, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;

    private async Task<(Guid ParcelId, string TraceId)> ShipUnderARequest(string correlationId)
    {
        var parcelId = Guid.NewGuid();
        using var request = new ActivitySource("tests").StartActivity("POST /parcels")!;
        CorrelationContext.Current = correlationId;
        try
        {
            await Bus().InvokeAsync(new ShipParcel(parcelId));
        }
        finally
        {
            CorrelationContext.Current = null;
        }

        return (parcelId, request.TraceId.ToHexString());
    }

    [Fact]
    public async Task An_integration_event_goes_out_with_its_key_correlation_trace_and_type_over_raw_json()
    {
        var (parcelId, traceId) = await ShipUnderARequest("corr-wire");

        var record = ReadOne(ParcelShipped.Topic, r => r.Message.Key == parcelId.ToString());

        Header(record, "correlation-id").Should().Be("corr-wire");
        Header(record, "traceparent").Should().StartWith($"00-{traceId}-");
        Header(record, "event-type").Should().Be(typeof(ParcelShipped).FullName);

        // The body stays plain JSON of the contract: readable by any stack, no Wolverine envelope.
        using var body = JsonDocument.Parse(record.Message.Value);
        body.RootElement.GetProperty("parcelId").GetGuid().Should().Be(parcelId);
        body.RootElement.TryGetProperty("partitionKey", out _).Should().BeFalse();
        // rereview-runtime N13: the body said "correlationId":null next to the header; the header is the one place.
        body.RootElement.TryGetProperty("correlationId", out _).Should().BeFalse();
    }

    [Fact]
    public async Task The_consumer_continues_the_correlation_and_the_trace()
    {
        var (parcelId, traceId) = await ShipUnderARequest("corr-consumer");

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!_seen.Received.ContainsKey(parcelId) && DateTime.UtcNow < deadline)
            await Task.Delay(100);

        _seen.Received.Should().ContainKey(parcelId);
        _seen.Received[parcelId].CorrelationId.Should().Be("corr-consumer");
        _seen.Received[parcelId].TraceId.Should().Be(traceId);
    }

    // probe4-consumer 5 over Kafka: an event read from a topic with no consumer in the service was lost silently.
    [Fact]
    public async Task An_event_read_from_kafka_without_a_consumer_stops_the_start()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddKotoWolverine();
        builder.Services.AddKotoApplication(o => o.ValidateHandlers = false);
        builder.UseWolverine(o =>
        {
            o.UseKotoKafka(_kafka.GetBootstrapAddress(), "kafka-wire-lonely", partitions: 1);
            o.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ShipParcelHandler));
            o.ListenToIntegrationEvent<ParcelLost>();
        });
        using var host = builder.Build();

        var start = () => host.StartAsync();

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain(typeof(ParcelLost).FullName!).And.Contain("no consumer handles it");
        await host.StopAsync();
    }

    [Fact]
    public async Task Auto_created_topics_get_the_partitions_from_UseKotoKafka()
    {
        await ShipUnderARequest("corr-partitions");
        ReadOne(ParcelShipped.Topic, _ => true);

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _kafka.GetBootstrapAddress() }).Build();
        var metadata = admin.GetMetadata(ParcelShipped.Topic, TimeSpan.FromSeconds(10));

        metadata.Topics.Single().Partitions.Should().HaveCount(Partitions);
    }

    [Fact]
    public async Task An_event_without_a_partition_key_goes_out_without_a_key()
    {
        await Bus().PublishAsync(new ParcelLost { OccurredAt = DateTimeOffset.UnixEpoch });

        var record = ReadOne(ParcelLost.Topic, _ => true);

        record.Message.Key.Should().BeNull();
        Header(record, "event-type").Should().Be(typeof(ParcelLost).FullName);
    }
}
