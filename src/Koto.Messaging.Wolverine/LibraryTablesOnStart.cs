using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// Creates Wolverine's envelope tables when the host is starting, in every environment, before any hosted service
/// starts (ADR-030 §8): they are the library's tables, the same in every service, not the domain's schema, and a
/// request never waits for them. A service without a message store (no durable outbox) has nothing to create.
/// </summary>
internal sealed class LibraryTablesOnStart(IServiceProvider services) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IWolverineRuntime>()?.Storage is { } storage)
            await storage.Admin.MigrateAsync(AutoCreate.CreateOrUpdate).ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
