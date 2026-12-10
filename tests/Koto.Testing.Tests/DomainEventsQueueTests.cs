using AwesomeAssertions;
using Koto.Testing.Architecture;
using QueuedEvents;

namespace Koto.Testing.Tests;

/// <summary>
/// Re-review reprobe-b N2: a domain event that does not survive the serializer of a durable queue is lost after a
/// restart. One test in the service finds every such event before it ships.
/// </summary>
public class DomainEventsQueueTests
{
    [Fact]
    public void An_event_whose_value_comes_back_changed_is_named_with_both_versions()
    {
        var act = () => DomainEvents.ShouldSurviveTheQueue(typeof(CoinsSent).Assembly);

        var message = act.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain(nameof(RateChanged)).And.Contain("\"Percent\":7").And.Contain("\"Percent\":0");
    }

    [Fact]
    public void Value_objects_with_private_constructors_ids_enums_and_lists_survive()
    {
        var act = () => DomainEvents.ShouldSurviveTheQueue(typeof(CoinsSent).Assembly);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().NotContain(nameof(CoinsSent));
    }

    [Fact]
    public void An_event_marked_NotPublished_never_travels_and_is_not_checked()
    {
        var act = () => DomainEvents.ShouldSurviveTheQueue(typeof(CoinsSent).Assembly);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().NotContain(nameof(WalletOpened));
    }

    [Fact]
    public void A_domain_whose_events_all_survive_passes()
    {
        var act = () => DomainEvents.ShouldSurviveTheQueue(typeof(PureDomain.Orders.Order).Assembly);

        act.Should().NotThrow();
    }
}
