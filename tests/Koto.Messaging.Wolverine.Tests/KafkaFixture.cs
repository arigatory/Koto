using Koto.Tests.Shared;
using Testcontainers.Kafka;

namespace Koto.Messaging.Wolverine.Tests;

/// <summary>
/// One Kafka broker for the tests of a class instead of one per test. Not one per assembly: the classes create the same
/// topics with different partition counts (<c>UseKotoKafka(…, partitions: …)</c>), and the first to start would decide
/// for the other.
/// </summary>
public sealed class KafkaFixture : IAsyncLifetime
{
    private KafkaContainer? _kafka;

    public string BootstrapAddress => _kafka!.GetBootstrapAddress();

    public async Task InitializeAsync()
    {
        TestDocker.Required("Kafka");
        _kafka = await ContainerStart.RunAsync("Kafka", () => new KafkaBuilder("confluentinc/cp-kafka:7.6.1").Build());
    }

    public Task DisposeAsync() => _kafka?.DisposeAsync().AsTask() ?? Task.CompletedTask;
}
