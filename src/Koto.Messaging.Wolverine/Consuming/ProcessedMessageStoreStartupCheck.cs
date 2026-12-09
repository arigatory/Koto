using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Runs when the host starts: the in-memory <see cref="IProcessedMessageStore"/> outside the <c>Development</c>
/// environment stops the application with a message that says what to register, unless it is chosen on purpose
/// (<see cref="KotoWolverineOptions.AllowInMemoryProcessedMessageStore"/>). Registered by <c>AddKotoWolverine</c>.
/// </summary>
internal sealed class ProcessedMessageStoreStartupCheck(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var environment = services.GetService<IHostEnvironment>();
        if (environment is null || environment.IsDevelopment())
            return Task.CompletedTask;
        if (services.GetRequiredService<IOptions<KotoWolverineOptions>>().Value.AllowInMemoryProcessedMessageStore)
            return Task.CompletedTask;
        if (services.GetService<IProcessedMessageStore>() is not InMemoryProcessedMessageStore)
            return Task.CompletedTask;

        throw new InvalidOperationException(
            $"Koto: consumers deduplicate events with the in-memory IProcessedMessageStore in the '{environment.EnvironmentName}' " +
            "environment. Its state is per process and lost on restart, so duplicates get through after a restart, a deploy " +
            "or a partition rebalance. Register a durable store: services.AddPostgresProcessedMessageStore(connectionString) " +
            "(package Koto.Messaging.Wolverine.Postgres). To keep the in-memory store on purpose, set " +
            "AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true).");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
