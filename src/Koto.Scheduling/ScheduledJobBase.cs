using Microsoft.Extensions.Logging;
using Quartz;

namespace Koto.Scheduling;

/// <summary>
/// Abstract base for scheduled jobs. Wraps <see cref="ExecuteAsync"/> with structured logging
/// (JobId, duration, success/failure) and ensures exceptions don't crash the Quartz scheduler.
/// Subclass this and implement <see cref="ExecuteAsync"/>.
/// </summary>
[DisallowConcurrentExecution]
public abstract class ScheduledJobBase : IJob, IScheduledJob
{
    /// <summary>The logger for job messages.</summary>
    protected ILogger Logger { get; }

    /// <inheritdoc/>
    public abstract string JobId { get; }

    /// <summary>Initializes the base with the required logger.</summary>
    protected ScheduledJobBase(ILogger<ScheduledJobBase> logger) => Logger = logger;

    /// <inheritdoc/>
    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        var started = DateTime.UtcNow;

        Logger.LogInformation("Job {JobId} started", JobId);

        try
        {
            await ExecuteAsync(ct).ConfigureAwait(false);
            var elapsed = DateTime.UtcNow - started;
            Logger.LogInformation("Job {JobId} completed in {ElapsedMs}ms", JobId, elapsed.TotalMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Logger.LogWarning("Job {JobId} was cancelled", JobId);
        }
        catch (Exception ex)
        {
            var elapsed = DateTime.UtcNow - started;
            Logger.LogError(ex, "Job {JobId} failed after {ElapsedMs}ms", JobId, elapsed.TotalMilliseconds);
            // JobExecutionException with refireImmediately: false is the Quartz idiom: the failure is
            // recorded and the trigger fires again at its next scheduled time.
            throw new JobExecutionException(ex, refireImmediately: false);
        }
    }

    /// <summary>Implement the job logic here.</summary>
    public abstract Task ExecuteAsync(CancellationToken ct);
}
