using System.Text.Json;
using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Domain.Tests;

public class DomainEventSerializationTests
{
    private sealed record OrderCreated(Guid OrderId) : DomainEvent;

    private sealed record OrderCancelled(Guid OrderId, DateTimeOffset CancelledAt) : DomainEvent;

    [Fact]
    public void EventId_survives_json_round_trip()
    {
        var original = new OrderCreated(Guid.NewGuid());

        var json = JsonSerializer.Serialize(original);
        var restored = JsonSerializer.Deserialize<OrderCreated>(json)!;

        restored.EventId.Should().Be(original.EventId);
        restored.OrderId.Should().Be(original.OrderId);
    }

    [Fact]
    public void Two_events_get_distinct_ids()
    {
        var a = new OrderCreated(Guid.NewGuid());
        var b = new OrderCreated(Guid.NewGuid());

        a.EventId.Should().NotBe(b.EventId);
    }

    [Fact]
    public void An_event_keeps_the_id_it_was_given_on_first_read()
    {
        var evt = new OrderCreated(Guid.NewGuid());

        evt.EventId.Should().NotBe(Guid.Empty).And.Be(evt.EventId);
    }

    // A translator that derives the id from its cause (outbox) sets it explicitly.
    [Fact]
    public void The_id_can_be_set_explicitly()
    {
        var id = Guid.NewGuid();

        new OrderCreated(Guid.NewGuid()) { EventId = id }.EventId.Should().Be(id);
    }

    // Time is a parameter: the event carries the time the model was given, never the wall clock.
    [Fact]
    public void A_domain_event_does_not_read_the_clock()
    {
        typeof(IDomainEvent).GetProperty("OccurredAt").Should().BeNull();
        typeof(DomainEvent).GetProperty("OccurredAt").Should().BeNull();

        var then = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        new OrderCancelled(Guid.NewGuid(), then).CancelledAt.Should().Be(then);
    }

    // The id is metadata of the envelope, not part of the fact: two records of the same fact are equal,
    // so a test can say order.DomainEvents.Should().Equal(new OrderCreated(id)).
    [Fact]
    public void Events_with_the_same_data_are_equal_whatever_their_ids()
    {
        var orderId = Guid.NewGuid();
        var a = new OrderCreated(orderId);
        var b = new OrderCreated(orderId);
        _ = a.EventId;

        a.Should().Be(b);
        a.GetHashCode().Should().Be(b.GetHashCode());
        a.Should().NotBe(new OrderCreated(Guid.NewGuid()));
    }
}
