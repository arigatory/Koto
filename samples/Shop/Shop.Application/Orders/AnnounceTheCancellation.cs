using Koto.Application;
using Koto.Domain;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

/// <summary>What other services hear about a cancelled order: a contract, versioned on its own.</summary>
public sealed record OrderCancelledIntegrationEvent : IntegrationEvent
{
    public const string Topic = "shop.order-cancelled";

    public required Guid OrderId { get; init; }

    public required string Reason { get; init; }
}

// A domain event becomes an integration event in a handler: it leaves the service with the commit of the cancellation,
// and never when the cancellation is refused.
#region snippet:publish-from-domain-event
public sealed class AnnounceTheCancellation(IIntegrationEventPublisher publisher, TimeProvider clock)
    : IDomainEventHandler<OrderCancelledDomainEvent>
{
    public async Task<AppResult> HandleAsync(OrderCancelledDomainEvent cancelled, CancellationToken ct)
    {
        await publisher.PublishAsync(new OrderCancelledIntegrationEvent
        {
            OrderId = cancelled.OrderId.Value,
            Reason = cancelled.Reason,
            OccurredAt = clock.GetUtcNow(),
        }, ct);
        return Result.Ok;
    }
}
#endregion
