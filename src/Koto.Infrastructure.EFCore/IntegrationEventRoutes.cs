using Koto.Application;
using Wolverine;
using Wolverine.Runtime.Routing;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// Hands an integration event to the outbox of the commit. <c>SendAsync</c>, not <c>PublishAsync</c>: Wolverine's
/// publish drops a message nobody receives without a word, send refuses it, and the commit rolls back (owner's
/// decision 4 of round 4). The start-up check sees only the assemblies it was given; this is the line behind it.
/// </summary>
internal static class IntegrationEventRoutes
{
    public static async Task SendAsync(IMessageBus outbox, IIntegrationEvent integrationEvent)
    {
        try
        {
            await outbox.SendAsync(integrationEvent).ConfigureAwait(false);
        }
        catch (IndeterminateRoutesException missing)
        {
            var name = integrationEvent.GetType().Name;
            throw new InvalidOperationException(
                $"Koto: the integration event {name} has no route — no Kafka topic and no consumer of this service " +
                "receives it — so it would be lost; the command is rolled back. Publish its contract assembly to Kafka " +
                $"(opts.PublishIntegrationEvents(typeof({name}).Assembly)) or consume it in this service (a consumer of " +
                $"{name} in an assembly given to UseKotoInProcessMessaging or UseKotoKafka).",
                missing);
        }
    }
}
