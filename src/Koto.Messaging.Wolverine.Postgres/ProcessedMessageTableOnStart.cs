using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Creates the store's table when the host is starting, before any hosted service starts consuming (ADR-030 §8): the
/// table is the library's, the same in every service, so it is never left to migrations or to the first claim.
/// Skipped when <see cref="PostgresProcessedMessageStoreOptions.AutoCreateSchema"/> is off.
/// </summary>
internal sealed class ProcessedMessageTableOnStart(
    PostgresProcessedMessageStore store, IOptions<PostgresProcessedMessageStoreOptions> options) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) =>
        options.Value.AutoCreateSchema ? store.CreateSchemaAsync(cancellationToken) : Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
