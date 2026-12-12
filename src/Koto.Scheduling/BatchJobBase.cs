using Microsoft.Extensions.Logging;

namespace Koto.Scheduling;

/// <summary>
/// Base for scheduled jobs that work through a large dataset page by page: register it with
/// <see cref="KotoSchedulingBuilder.AddJob{TJob}"/> like any <see cref="ScheduledJobBase"/>.
/// Pages are read by keyset: <see cref="FetchBatchAsync"/> gets the last item of the previous page and
/// returns the items after it, so processing that removes items from the selection ("send the unsent")
/// skips nothing. A failure of one item is logged and the job goes on; cancellation stops the job.
/// </summary>
/// <typeparam name="TItem">The type of item being processed.</typeparam>
public abstract class BatchJobBase<TItem> : ScheduledJobBase
    where TItem : class
{
    /// <summary>Number of items fetched per page. Override to change the batch size.</summary>
    protected virtual int BatchSize => 100;

    /// <summary>Initializes the base with the required logger.</summary>
    protected BatchJobBase(ILogger<ScheduledJobBase> logger) : base(logger) { }

    /// <inheritdoc/>
    public sealed override async Task ExecuteAsync(CancellationToken ct)
    {
        TItem? last = null;
        var processed = 0;
        var failed = 0;

        while (true)
        {
            var batch = await FetchBatchAsync(last, BatchSize, ct).ConfigureAwait(false);
            if (batch.Count == 0) break;

            Logger.LogDebug("Job {JobId} processing a batch of {Count}", JobId, batch.Count);

            foreach (var item in batch)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await ProcessItemAsync(item, ct).ConfigureAwait(false);
                    processed++;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
                {
                    failed++;
                    Logger.LogError(ex, "Job {JobId} failed to process {Item}", JobId, item);
                }
            }

            if (batch.Count < BatchSize) break;
            last = batch[^1];
        }

        Logger.LogInformation("Job {JobId} finished: processed={Processed} failed={Failed}", JobId, processed, failed);
    }

    /// <summary>
    /// Fetches up to <paramref name="batchSize"/> items that come after <paramref name="after"/> in a stable
    /// order (<c>null</c> for the first page), e.g. <c>WHERE id &gt; @after.Id ORDER BY id LIMIT @batchSize</c>.
    /// Return an empty list when there is nothing left.
    /// </summary>
    protected abstract Task<IReadOnlyList<TItem>> FetchBatchAsync(TItem? after, int batchSize, CancellationToken ct);

    /// <summary>Processes a single item. Throw to mark it as failed (the batch continues).</summary>
    protected abstract Task ProcessItemAsync(TItem item, CancellationToken ct);
}
