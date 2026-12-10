using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Runs once the host has started: a service whose Wolverine handlers deduplicate through
/// <see cref="IProcessedMessageStore"/> (consumers on <see cref="IntegrationEventConsumerBase{TEvent}"/> and any other
/// handler that takes the store) does not run outside the <c>Development</c> environment with the in-memory store,
/// unless it is chosen on purpose (<see cref="KotoWolverineOptions.AllowInMemoryProcessedMessageStore"/>). A service
/// without such handlers (a publisher only) needs no durable store. Registered by <c>AddKotoWolverine</c>.
/// </summary>
internal sealed class ProcessedMessageStoreStartupCheck(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // After Wolverine has started: its handler graph is complete by then.
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var environment = services.GetService<IHostEnvironment>();
        if (environment is null || environment.IsDevelopment())
            return Task.CompletedTask;
        if (services.GetRequiredService<IOptions<KotoWolverineOptions>>().Value.AllowInMemoryProcessedMessageStore)
            return Task.CompletedTask;
        if (services.GetService<IProcessedMessageStore>() is not InMemoryProcessedMessageStore)
            return Task.CompletedTask;

        var deduplicating = DeduplicatingHandlers().ToList();
        if (deduplicating.Count == 0)
            return Task.CompletedTask;

        throw new InvalidOperationException(
            $"Koto: {string.Join(", ", deduplicating.Select(t => t.Name))} deduplicate events with the in-memory " +
            $"IProcessedMessageStore in the '{environment.EnvironmentName}' environment. Its state is per process and lost on " +
            "restart, so duplicates get through after a restart, a deploy or a partition rebalance. Register a durable store: " +
            "services.AddPostgresProcessedMessageStore(connectionString) (package Koto.Messaging.Wolverine.Postgres). To keep " +
            "the in-memory store on purpose, set AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true).");
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private IEnumerable<Type> DeduplicatingHandlers()
    {
        // Registered by UseWolverine; a service without Wolverine has no consumers.
        if (services.GetService<HandlerGraph>() is not { } handlers)
            return [];

        // A consumer takes the store in its constructor; a DomainEventHandler<TEvent> takes it as a parameter of HandleAsync.
        return handlers.Chains
            .SelectMany(chain => chain.Handlers)
            .Where(handler => TakesTheStore(handler.Method.GetParameters())
                              || handler.HandlerType.GetConstructors().Any(c => TakesTheStore(c.GetParameters())))
            .Select(handler => handler.HandlerType)
            .Distinct();

        static bool TakesTheStore(System.Reflection.ParameterInfo[] parameters) =>
            parameters.Any(p => p.ParameterType == typeof(IProcessedMessageStore));
    }
}
