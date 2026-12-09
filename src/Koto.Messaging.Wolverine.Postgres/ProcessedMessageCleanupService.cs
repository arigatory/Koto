using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Periodically deletes expired deduplication entries via
/// <see cref="PostgresProcessedMessageStore.DeleteExpiredAsync"/>.
/// </summary>
internal sealed class ProcessedMessageCleanupService : BackgroundService
{
    private readonly PostgresProcessedMessageStore _store;
    private readonly TimeSpan _interval;
    private readonly ILogger<ProcessedMessageCleanupService> _logger;

    public ProcessedMessageCleanupService(
        PostgresProcessedMessageStore store,
        IOptions<PostgresProcessedMessageStoreOptions> options,
        ILogger<ProcessedMessageCleanupService> logger)
    {
        _store = store;
        _interval = options.Value.CleanupInterval;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                await CleanUpAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // A normal stop: the task ends as completed, so no host version reports it as a failed BackgroundService.
        }
    }

    private async Task CleanUpAsync(CancellationToken stoppingToken)
    {
        try
        {
            var deleted = await _store.DeleteExpiredAsync(stoppingToken).ConfigureAwait(false);
            if (deleted > 0)
                _logger.LogInformation("Deleted {Count} expired processed-message entries", deleted);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Processed-message cleanup failed; will retry next interval");
        }
        catch (Exception) when (stoppingToken.IsCancellationRequested)
        {
            // The stop interrupted a cleanup (Npgsql may wrap the cancellation): not an error, the next start cleans up.
        }
    }
}
