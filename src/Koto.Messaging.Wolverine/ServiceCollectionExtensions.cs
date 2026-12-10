using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Publishing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Koto.Messaging.Wolverine;

/// <summary>DI registration helpers for <c>Koto.Messaging.Wolverine</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Wolverine-backed implementations of Koto messaging abstractions: the integration event publisher,
    /// the integration command dispatcher, the in-memory <see cref="IProcessedMessageStore"/> (replaced by
    /// <c>AddPostgresProcessedMessageStore</c> regardless of the call order) and <see cref="ICorrelationIdAccessor"/>.
    /// </summary>
    /// <remarks>
    /// Outside the <c>Development</c> environment the host does not start with the in-memory store, unless
    /// <see cref="KotoWolverineOptions.AllowInMemoryProcessedMessageStore"/> is set. Configure the transport separately:
    /// <c>builder.UseWolverine(opts => opts.UseKotoKafka(...))</c>.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional configuration for <see cref="KotoWolverineOptions"/>.</param>
    public static IServiceCollection AddKotoWolverine(
        this IServiceCollection services,
        Action<KotoWolverineOptions>? configure = null)
    {
        services.Configure<KotoWolverineOptions>(opts => configure?.Invoke(opts));

        services.AddScoped<IIntegrationEventPublisher, WolverineIntegrationEventPublisher>();
        services.AddScoped<IIntegrationCommandDispatcher, WolverineIntegrationCommandDispatcher>();
        services.TryAddSingleton<ICorrelationIdAccessor, CorrelationIdAccessor>();

        // TryAdd: the durable registration wins regardless of call order.
        services.TryAddSingleton<IProcessedMessageStore>(sp => new InMemoryProcessedMessageStore(
            sp.GetRequiredService<IOptions<KotoWolverineOptions>>(),
            sp.GetService<TimeProvider>()));
        services.AddHostedService<ProcessedMessageStoreStartupCheck>();

        // The reaction of DomainEventHandler<TEvent>: its command and the mark "handled" in one transaction (ADR-036).
        // A factory: a service with consumers only (no AddKotoApplication, no dispatcher) must still pass the container's
        // validation at startup; the dispatcher is needed only when a domain event handler runs.
        services.TryAddTransient<ICommandHandler<DomainEventReaction, bool>>(sp => new DomainEventReactionHandler(
            sp.GetRequiredService<ICqrsDispatcher>(),
            sp.GetRequiredService<IProcessedMessageStore>(),
            sp.GetServices<IUnitOfWork>()));

        return services;
    }
}
