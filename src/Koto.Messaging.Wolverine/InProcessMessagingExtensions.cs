using System.Reflection;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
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
    /// Wolverine handlers inside the service — consumers of integration events the service publishes to itself,
    /// subscribers of a worker without Kafka — get what Kafka consumers get: discovery in the listed assemblies, durable
    /// local queues (a message committed by the outbox survives a crash and is handled after restart), correlation on
    /// every handler, and the Koto retry policy (fast retries, then delayed ones, dead letter only after all attempts).
    /// <see cref="WolverineOptionsExtensions.UseKotoKafka"/> calls this itself; call it directly in a service without Kafka.
    /// <para>
    /// One road (ADR-042): command, query and domain event handlers of Koto are not Wolverine handlers, even in the
    /// listed assemblies — they run through <c>ICqrsDispatcher</c> only. A Wolverine handler that takes storage (a
    /// <c>DbContext</c>, a Marten session, <c>IUnitOfWork</c>, a repository, <c>IIntegrationEventPublisher</c>) stops the
    /// start: it sends a command instead.
    /// </para>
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
        // A class named *Handler with HandleAsync(TCommand) fits Wolverine's conventions: without this, Wolverine runs it
        // as its own handler, past validation, transaction and logging.
        options.Discovery.CustomizeHandlerDiscovery(types => types.Excludes.WithCondition(
            "Koto command, query and domain event handlers run through ICqrsDispatcher", IsKotoHandler));

        // The policies below must not be added twice (UseKotoKafka and a direct call): the first rule would win anyway,
        // but the second middleware would run twice.
        if (options.Services.Any(d => d.ServiceType == typeof(InProcessMessagingMarker)))
            return options;
        options.Services.AddSingletonMarker();

        options.Policies.UseDurableLocalQueues();
        // The library's tables exist before anything starts, in every environment (ADR-030 §8).
        options.Services.AddSingleton<IHostedService, LibraryTablesOnStart>();

        // The dispatcher is built from the scope's provider (the handler chain of a command is resolved per command
        // type), which Wolverine 6 refuses to inline by default: without this a handler that takes it failed on its first
        // message, not at startup.
        options.CodeGeneration.AlwaysUseServiceLocationFor<ICqrsDispatcher>();
        // Correlation: every handler takes the id of its incoming envelope, every message sent or published from a flow
        // with an explicit id (a request) carries that id (ADR-031).
        options.Policies.AddMiddleware(typeof(CorrelationIdMiddleware));
        options.MetadataRules.Add(new WolverineCorrelation.OutgoingRule());

        // Wolverine handlers send commands; they do not touch storage (checked once the host has started, ADR-042).
        var registrations = options.Services;
        options.Services.AddSingleton<IHostedService>(sp => new StorageInWolverineHandlersCheck(sp, registrations));

        // Without a policy Wolverine moves a message to dead letter right after the first exception — and with
        // subscriptions to several sources the race "the prerequisite event has not been handled yet" is a normal
        // situation: the handler throws, and the message must be RETRIED, not lost. Fast inline retries absorb short
        // races; delayed ones cover long tails (with a durable queue they also survive a restart); dead letter comes
        // only after all attempts. A handler's own rule (static Configure(HandlerChain)) is read first; a service-wide
        // rule added after this one is not: this one matches every exception.
        options.Policies.OnException<Exception>()
            .RetryWithCooldown(
                TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3))
            .Then.ScheduleRetry(
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60))
            .Then.MoveToErrorQueue();

        return options;
    }

    private static bool IsKotoHandler(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() is var definition
            && (definition == typeof(ICommandHandler<>) || definition == typeof(ICommandHandler<,>)
                || definition == typeof(IQueryHandler<,>) || definition == typeof(IDomainEventHandler<>)));

    private static void AddSingletonMarker(this Microsoft.Extensions.DependencyInjection.IServiceCollection services) =>
        services.Add(new Microsoft.Extensions.DependencyInjection.ServiceDescriptor(
            typeof(InProcessMessagingMarker), new InProcessMessagingMarker()));

    private sealed class InProcessMessagingMarker;
}
