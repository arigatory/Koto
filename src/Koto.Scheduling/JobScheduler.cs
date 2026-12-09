using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Quartz;

namespace Koto.Scheduling;

/// <summary>A job added with <see cref="KotoSchedulingBuilder.AddJob{TJob}"/>.</summary>
internal sealed record JobRegistration(Type JobType, string CronExpression);

/// <summary>
/// Schedules the registered jobs before Quartz starts. The job key is <see cref="IScheduledJob.JobId"/>.
/// An existing trigger is replaced only when its cron expression changed: in a cluster, a replica that
/// starts while another one is firing the job must not reset the trigger and fire it a second time.
/// </summary>
internal sealed class JobScheduler(
    ISchedulerFactory schedulers,
    IServiceProvider services,
    IEnumerable<JobRegistration> registrations) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        var scheduler = await schedulers.GetScheduler(cancellationToken).ConfigureAwait(false);
        var seen = new Dictionary<string, Type>(StringComparer.Ordinal);

        foreach (var registration in registrations)
        {
            var jobId = JobIdOf(registration.JobType);
            if (!seen.TryAdd(jobId, registration.JobType))
            {
                throw new InvalidOperationException(
                    $"{registration.JobType.Name} and {seen[jobId].Name} have the same JobId \"{jobId}\"; a JobId identifies one job.");
            }

            var jobKey = new JobKey(jobId);
            var job = JobBuilder.Create(registration.JobType).WithIdentity(jobKey).StoreDurably().Build();
            var trigger = TriggerBuilder.Create()
                .WithIdentity($"{jobId}.trigger")
                .ForJob(jobKey)
                .WithCronSchedule(registration.CronExpression)
                .Build();

            await scheduler.AddJob(job, replace: true, cancellationToken).ConfigureAwait(false);

            switch (await scheduler.GetTrigger(trigger.Key, cancellationToken).ConfigureAwait(false))
            {
                case null:
                    try
                    {
                        await scheduler.ScheduleJob(trigger, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ObjectAlreadyExistsException)
                    {
                        // Another replica scheduled it a moment ago.
                    }

                    break;
                case ICronTrigger existing when existing.CronExpressionString == registration.CronExpression:
                    break;
                default:
                    await scheduler.RescheduleJob(trigger.Key, trigger, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private string JobIdOf(Type jobType)
    {
        using var scope = services.CreateScope();
        var jobId = ((IScheduledJob)scope.ServiceProvider.GetRequiredService(jobType)).JobId;
        if (string.IsNullOrWhiteSpace(jobId))
        {
            throw new InvalidOperationException(
                $"{jobType.Name}.JobId is empty: give the job a stable id such as \"orders.send-daily-digest\".");
        }

        return jobId;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
