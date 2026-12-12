using System.Text.Json;
using AwesomeAssertions;
using Koto.Application;

namespace Koto.Application.Tests;

public class IntegrationEventSerializationTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed record OrderPlacedIntegrationEvent(Guid OrderId, decimal Total) : IntegrationEvent;

    [Fact]
    public void EventId_and_OccurredAt_survive_json_round_trip()
    {
        var original = new OrderPlacedIntegrationEvent(Guid.NewGuid(), 99.5m) { OccurredAt = Noon };

        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<OrderPlacedIntegrationEvent>(json)!;

        // Consumers deduplicate by EventId — it must be the producer's id, not a fresh one.
        restored.EventId.Should().Be(original.EventId);
        restored.OccurredAt.Should().Be(Noon);
        restored.Total.Should().Be(99.5m);
    }

    // rereview-runtime N13: the body said "correlationId":null while the correlation went in a header. The contract has
    // no such field: the correlation is transport metadata.
    [Fact]
    public void The_body_of_an_event_carries_no_correlation_field()
    {
        var json = JsonSerializer.Serialize(new OrderPlacedIntegrationEvent(Guid.NewGuid(), 1m) { OccurredAt = Noon },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        json.Should().NotContainEquivalentOf("correlation");
    }

    // The time comes from the producer's TimeProvider (or the domain's now): the base reads no clock, and the
    // compiler asks for it — OccurredAt is required.
    [Fact]
    public void OccurredAt_is_the_time_the_producer_gave()
    {
        typeof(IntegrationEvent).GetProperty(nameof(IntegrationEvent.OccurredAt))!
            .GetCustomAttributes(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), false)
            .Should().NotBeEmpty();

        new OrderPlacedIntegrationEvent(Guid.NewGuid(), 1m) { OccurredAt = Noon }.OccurredAt.Should().Be(Noon);
    }

    // A translator derives a deterministic id from the domain event it answers, so a retry is deduplicated.
    [Fact]
    public void EventId_can_be_set_and_is_otherwise_stable()
    {
        var id = Guid.NewGuid();
        new OrderPlacedIntegrationEvent(Guid.NewGuid(), 1m) { OccurredAt = Noon, EventId = id }.EventId.Should().Be(id);

        var generated = new OrderPlacedIntegrationEvent(Guid.NewGuid(), 1m) { OccurredAt = Noon };
        generated.EventId.Should().NotBe(Guid.Empty).And.Be(generated.EventId);
    }

    [Fact]
    public void A_message_without_OccurredAt_is_rejected_on_read()
    {
        var act = () => JsonSerializer.Deserialize<OrderPlacedIntegrationEvent>("""{"orderId":"00000000-0000-0000-0000-000000000001","total":1}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        act.Should().Throw<JsonException>().WithMessage("*occurredAt*");
    }
}
