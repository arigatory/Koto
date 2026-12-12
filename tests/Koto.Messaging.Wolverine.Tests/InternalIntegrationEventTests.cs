using System.Collections.Concurrent;
using AwesomeAssertions;
using Confluent.Kafka;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ParcelContracts;
using Testcontainers.Kafka;
using Wolverine;
using Wolverine.Runtime;

namespace Koto.Messaging.Wolverine.Tests.Internal;

/// <summary>
/// Work after the commit (a letter, a cache entry) is an integration event the service consumes itself. Its type lives
/// in the service, not in the contract assembly given to <c>PublishIntegrationEvents</c>, so it never reaches Kafka,
/// even with a <c>Topic</c> constant: Wolverine routes it to the local queue of its consumer.
/// </summary>
public sealed record LetterRequested(Guid UserId) : IntegrationEvent
{
    public const string Topic = "tests.letter-requested";   // a constant alone does not route to Kafka
}

/// <summary>An internal event that nobody consumes and no contract assembly lists.</summary>
public sealed record NobodyListens(Guid Id) : IntegrationEvent;

public sealed record SendLetter(Guid UserId) : ICommand;

public sealed class SendLetterHandler(InternalIntegrationEventTests.Letters letters) : ICommandHandler<SendLetter>
{
    public Task<AppResult> HandleAsync(SendLetter command, CancellationToken ct = default)
    {
        letters.Sent.Add(command.UserId);
        return Task.FromResult(AppResult.Ok);
    }
}

public sealed class LetterRequestedConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<LetterRequested>> logger)
    : IntegrationEventConsumerBase<LetterRequested>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(LetterRequested @event, CancellationToken ct) => new(new SendLetter(@event.UserId));
}

public sealed class InternalIntegrationEventTests : IAsyncLifetime
{
    public sealed class Letters
    {
        public ConcurrentBag<Guid> Sent { get; } = [];
    }

    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.1").Build();
    private readonly Letters _letters = new();
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _kafka.StartAsync();

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.Services.AddKotoWolverine();
        builder.Services.AddSingleton(_letters);
        builder.Services.AddKotoApplication(o => o.ValidateHandlers = false);
        builder.Services.AddTransient<ICommandHandler<SendLetter>, SendLetterHandler>();
        builder.UseWolverine(o =>
        {
            o.UseKotoKafka(_kafka.GetBootstrapAddress(), "internal-event-tests", partitions: 1);
            o.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LetterRequestedConsumer));
            o.PublishIntegrationEvents(typeof(ParcelShipped).Assembly);   // the contracts: ParcelShipped, ParcelLost
        });
        _host = builder.Build();
        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _kafka.DisposeAsync();
    }

    private Uri[] Destinations(object message) =>
        _host.Services.GetRequiredService<IWolverineRuntime>().RoutingFor(message.GetType())
            .RouteForPublish(message, null).Select(e => e.Destination!).ToArray();

    private IMessageBus Bus() => _host.Services.CreateScope().ServiceProvider.GetRequiredService<IMessageBus>();

    private IReadOnlyList<string> Topics()
    {
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = _kafka.GetBootstrapAddress() }).Build();
        return admin.GetMetadata(TimeSpan.FromSeconds(10)).Topics.Select(t => t.Topic).ToList();
    }

    [Fact]
    public async Task An_integration_event_outside_the_contract_assemblies_goes_to_its_consumer_in_the_service_and_not_to_Kafka()
    {
        var userId = Guid.NewGuid();
        var letter = new LetterRequested(userId) { OccurredAt = DateTimeOffset.UnixEpoch };

        Destinations(letter).Should().ContainSingle().Which.Scheme.Should().Be("local");
        Destinations(new ParcelShipped { OccurredAt = DateTimeOffset.UnixEpoch })
            .Should().ContainSingle().Which.Scheme.Should().Be("kafka", "the contract next to it does go to Kafka");

        await Bus().PublishAsync(letter);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!_letters.Sent.Contains(userId) && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        _letters.Sent.Should().Contain(userId);
        Topics().Should().NotContain(LetterRequested.Topic);
    }

    // Wolverine's own behaviour, not Koto's: a published message without a route is dropped without an error.
    [Fact]
    public async Task An_internal_event_without_a_consumer_goes_nowhere_and_publishing_it_does_not_fail()
    {
        var nobody = new NobodyListens(Guid.NewGuid()) { OccurredAt = DateTimeOffset.UnixEpoch };

        Destinations(nobody).Should().BeEmpty();
        var publish = () => Bus().PublishAsync(nobody).AsTask();
        await publish.Should().NotThrowAsync();
    }
}
