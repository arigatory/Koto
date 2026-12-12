using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Wolverine logs a failed attempt at the level of its handler chain, whatever the exception. A consumer of
/// <see cref="IntegrationEventConsumerBase{TEvent}"/> logs its attempts itself — "not answered yet" at Warning without a
/// stack trace, an exception at Error — so its chain logs failures at Debug (probe4-consumer 5).
/// </summary>
internal sealed class ConsumerFailureLog : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(c => c.Handlers.Count > 0 && c.Handlers.All(h => IsEventConsumer(h.HandlerType))))
            chain.FailureLogLevel = LogLevel.Debug;
    }

    private static bool IsEventConsumer(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(IntegrationEventConsumerBase<>))
                return true;
        }

        return false;
    }
}
