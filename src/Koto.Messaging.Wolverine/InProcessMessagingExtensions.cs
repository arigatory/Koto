using System.Reflection;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ErrorHandling;

namespace Koto.Messaging.Wolverine;

/// <summary>The in-process side of Koto messaging: how handlers inside one service receive messages (ADR-030).</summary>
public static class InProcessMessagingExtensions
{
    /// <summary>
    /// Handlers inside the service — domain event handlers, translators, subscribers of a worker without Kafka — get
    /// what Kafka consumers get: discovery in the listed assemblies, durable local queues (a message committed by the
    /// outbox survives a crash and is handled after restart), correlation on every handler, and the Koto retry policy
    /// (fast retries, then delayed ones, dead letter only after all attempts). <see cref="WolverineOptionsExtensions.UseKotoKafka"/>
    /// calls this itself; call it directly in a service without Kafka.
    /// <para>
    /// Durable queues keep their messages in the message store, so the service also needs one:
    /// <c>UseKotoDurableOutbox</c> (EF Core) or <c>AddKotoMarten</c>.
    /// </para>
    /// </summary>
    /// <param name="options">The Wolverine options.</param>
    /// <param name="handlerAssemblies">Assemblies with handlers (Wolverine itself scans only the entry assembly).</param>
    public static WolverineOptions UseKotoInProcessMessaging(this WolverineOptions options, params Assembly[] handlerAssemblies)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handlerAssemblies);

        foreach (var assembly in handlerAssemblies)
            options.Discovery.IncludeAssembly(assembly);

        // The policies below must not be added twice (UseKotoKafka and a direct call): the first rule would win anyway,
        // but the second middleware would run twice.
        if (options.Services.Any(d => d.ServiceType == typeof(InProcessMessagingMarker)))
            return options;
        options.Services.AddSingletonMarker();

        options.Policies.UseDurableLocalQueues();

        // A durable queue reads messages back from storage (after a restart, for a delayed retry): a domain event with a
        // value object (private constructor, a factory) must deserialize, or it lands in the dead letter queue (ADR-036).
        options.UseSystemTextJsonForSerialization(json => Koto.Application.DomainEventJson.Configure(json));

        // The dispatcher and the publisher are built from the scope's provider (the handler chain of a command is
        // resolved per command type), which Wolverine 6 refuses to inline by default: without this a handler that
        // takes them failed on its first message, not at startup (ADR-036).
        options.CodeGeneration.AlwaysUseServiceLocationFor<Koto.Application.ICqrsDispatcher>();
        options.CodeGeneration.AlwaysUseServiceLocationFor<Koto.Application.IIntegrationEventPublisher>();
        // Correlation: every handler takes the id of its incoming envelope, every message sent or published from a flow
        // with an explicit id (a request) carries that id (ADR-031).
        options.Policies.AddMiddleware(typeof(CorrelationIdMiddleware));
        options.MetadataRules.Add(new WolverineCorrelation.OutgoingRule());

        // A domain event handler that changes an aggregate must commit it (checked once the host has started, ADR-036).
        options.Services.AddSingleton<IHostedService>(
            sp => new DomainEventHandlersCheck(sp));

        // Without a policy Wolverine moves a message to dead letter right after the first exception — and with
        // subscriptions to several sources the race "the prerequisite event has not been handled yet" is a normal
        // situation: the handler throws, and the message must be RETRIED, not lost. Fast inline retries absorb short
        // races; delayed ones cover long tails (with a durable queue they also survive a restart); dead letter comes
        // only after all attempts. More specific service policies (by exception type) take precedence.
        options.Policies.OnException<Exception>()
            .RetryWithCooldown(
                TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3))
            .Then.ScheduleRetry(
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60))
            .Then.MoveToErrorQueue();

        return options;
    }

    private static void AddSingletonMarker(this Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
        services.Add(new Microsoft.Extensions.DependencyInjection.ServiceDescriptor(
            typeof(InProcessMessagingMarker), new InProcessMessagingMarker()));

    private sealed class InProcessMessagingMarker;
}
