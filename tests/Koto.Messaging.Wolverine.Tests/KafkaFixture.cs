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
    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.1").Build();

    public string BootstrapAddress => _kafka.GetBootstrapAddress();

    public Task InitializeAsync()
    {
        TestDocker.Required("Kafka");
        return _kafka.StartAsync();
    }

    public Task DisposeAsync() => _kafka.DisposeAsync().AsTask();
}
