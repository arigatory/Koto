using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Publishing;
using NSubstitute;

namespace Koto.Messaging.Wolverine.Tests;

public interface IOutboxUnitOfWork : IUnitOfWork, IIntegrationEventOutbox;

public class WolverineIntegrationEventPublisherTests
{
    private sealed record OrderPlaced(string OrderId) : IntegrationEvent;

    [Fact]
    public async Task An_event_is_handed_to_the_unit_of_work_and_sent_with_its_commit()
    {
        var unitOfWork = Substitute.For<IOutboxUnitOfWork>();
        var publisher = new WolverineIntegrationEventPublisher([unitOfWork]);
        var @event = new OrderPlaced("ord-1") { OccurredAt = DateTimeOffset.UnixEpoch };

        await publisher.PublishAsync(@event);

        unitOfWork.Received(1).Enqueue(@event);
    }

    [Fact]
    public async Task Without_a_unit_of_work_publishing_is_refused_instead_of_sent_outside_a_transaction()
    {
        var publisher = new WolverineIntegrationEventPublisher([]);

        var act = () => publisher.PublishAsync(new OrderPlaced("ord-2") { OccurredAt = DateTimeOffset.UnixEpoch });

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*OrderPlaced*no IUnitOfWork*AddKotoEFCore*");
    }

    [Fact]
    public async Task A_unit_of_work_that_cannot_carry_integration_events_is_named_in_the_refusal()
    {
        var publisher = new WolverineIntegrationEventPublisher([Substitute.For<IUnitOfWork>()]);

        var act = () => publisher.PublishAsync(new OrderPlaced("ord-3") { OccurredAt = DateTimeOffset.UnixEpoch });

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*IIntegrationEventOutbox*");
    }
}
