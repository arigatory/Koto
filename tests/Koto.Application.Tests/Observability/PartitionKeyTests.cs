using System.Text.Json;
using AwesomeAssertions;

namespace Koto.Application.Tests.Observability;

public sealed class PartitionKeyTests
{
    private sealed record OrderShipped(Guid OrderId) : IntegrationEvent
    {
        protected override string? PartitionKey => OrderId.ToString();
    }

    private sealed record NewsletterSent : IntegrationEvent;

    [Fact]
    public void The_partition_key_is_the_override_and_stays_out_of_the_json_body()
    {
        var orderId = Guid.NewGuid();
        IIntegrationEvent shipped = new OrderShipped(orderId) { OccurredAt = DateTimeOffset.UnixEpoch };

        shipped.PartitionKey.Should().Be(orderId.ToString());
        JsonSerializer.Serialize(new OrderShipped(orderId) { OccurredAt = DateTimeOffset.UnixEpoch }, JsonSerializerOptions.Web).Should().NotContainEquivalentOf("partitionKey");
    }

    [Fact]
    public void An_event_without_an_override_has_no_key()
    {
        ((IIntegrationEvent)new NewsletterSent { OccurredAt = DateTimeOffset.UnixEpoch }).PartitionKey.Should().BeNull();
    }
}
