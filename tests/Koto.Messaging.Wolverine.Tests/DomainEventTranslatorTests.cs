using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;

namespace Koto.Messaging.Wolverine.Tests;

public sealed record PointsTransferred(Guid TransferId, int Points) : DomainEvent;

public sealed record PointsTransferredIntegrationEvent(Guid TransferId, int Points) : IntegrationEvent;

public sealed record PointsAudited(Guid TransferId) : IntegrationEvent;

public sealed class PointsTransferredTranslator : DomainEventTranslator<PointsTransferred, PointsTransferredIntegrationEvent>
{
    protected override PointsTransferredIntegrationEvent Translate(PointsTransferred transferred) =>
        new(transferred.TransferId, transferred.Points) { OccurredAt = DateTimeOffset.UnixEpoch };
}

public sealed class PointsAuditTranslator : DomainEventTranslator<PointsTransferred, PointsAudited>
{
    protected override PointsAudited Translate(PointsTransferred transferred) => new(transferred.TransferId) { OccurredAt = DateTimeOffset.UnixEpoch };
}

/// <summary>
/// Runtime I9, probe-b I5 of the 2026-12 review: a translator that runs again for the same domain event must publish
/// the same integration event, not a "new" one with a random id that the receiver's deduplication lets through.
/// </summary>
public class DomainEventTranslatorTests
{
    [Fact]
    public void Running_again_for_the_same_domain_event_gives_the_same_event_id()
    {
        var transferred = new PointsTransferred(Guid.NewGuid(), 5);
        var translator = new PointsTransferredTranslator();

        var first = translator.Handle(transferred);
        var again = translator.Handle(transferred);

        again.EventId.Should().Be(first.EventId);
        again.Should().Be(first);
    }

    [Fact]
    public void Different_domain_events_give_different_ids()
    {
        var translator = new PointsTransferredTranslator();

        translator.Handle(new PointsTransferred(Guid.NewGuid(), 5)).EventId
            .Should().NotBe(translator.Handle(new PointsTransferred(Guid.NewGuid(), 5)).EventId);
    }

    [Fact]
    public void Two_integration_events_of_one_domain_event_get_different_ids()
    {
        var transferred = new PointsTransferred(Guid.NewGuid(), 5);

        new PointsAuditTranslator().Handle(transferred).EventId
            .Should().NotBe(new PointsTransferredTranslator().Handle(transferred).EventId);
    }

    [Fact]
    public void The_id_is_a_version_5_uuid_and_keeps_the_payload()
    {
        var transferred = new PointsTransferred(Guid.NewGuid(), 7);

        var integrationEvent = new PointsTransferredTranslator().Handle(transferred);

        integrationEvent.EventId.Version.Should().Be(5);
        integrationEvent.TransferId.Should().Be(transferred.TransferId);
        integrationEvent.Points.Should().Be(7);
    }
}
