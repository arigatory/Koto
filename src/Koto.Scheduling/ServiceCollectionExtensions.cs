using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Quartz;

namespace Koto.Scheduling;

/// <summary>DI registration helpers for <c>Koto.Scheduling</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Configures Quartz.NET and returns a <see cref="KotoSchedulingBuilder"/> for adding jobs.
    /// </summary>
    /// <remarks>
    /// Jobs are kept in memory by default: every replica runs every job. For several replicas
    /// (HPA), call <see cref="KotoSchedulingBuilder.UseJobStore"/> on the builder: the clustered
    /// PostgreSQL job store runs each firing on one replica only.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Callback to add jobs and configure clustering.</param>
    public static IServiceCollection AddKotoScheduling(
        this IServiceCollection services,
        Action<KotoSchedulingBuilder>? configure = null)
    {
        services.AddQuartz(quartz =>
        {
            quartz.UseSimpleTypeLoader();
            quartz.UseInMemoryStore(); // replaced by UseJobStore for clustering
        });

        // Start order: the schema of UseJobStore, then the jobs, then Quartz itself.
        var builder = new KotoSchedulingBuilder(services);
        configure?.Invoke(builder);

        services.AddHostedService<JobScheduler>();
        services.AddQuartzHostedService(opts => opts.WaitForJobsToComplete = true);

        return services;
    }
}

/// <summary>Fluent builder for registering <see cref="IScheduledJob"/> implementations.</summary>
public sealed class KotoSchedulingBuilder
{
    private readonly IServiceCollection _services;

    internal KotoSchedulingBuilder(IServiceCollection services) => _services = services;

    /// <summary>
    /// Registers <typeparamref name="TJob"/> as a Quartz job with the given cron expression.
    /// The job is added to the DI container as a transient service; its <see cref="IScheduledJob.JobId"/>
    /// is the Quartz job key (read once at start from an instance resolved in a scope). In the clustered
    /// store an existing trigger is replaced only when the cron expression changed.
    /// </summary>
    /// <typeparam name="TJob">The job type. Must extend <see cref="ScheduledJobBase"/>.</typeparam>
    /// <param name="cronExpression">
    /// Quartz cron expression, e.g. <c>"0 0 8 * * ?"</c> for 08:00 every day.
    /// </param>
    public KotoSchedulingBuilder AddJob<TJob>(string cronExpression)
        where TJob : ScheduledJobBase
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cronExpression);
        if (!CronExpression.IsValidExpression(cronExpression))
            throw new ArgumentException($"\"{cronExpression}\" is not a Quartz cron expression.", nameof(cronExpression));

        _services.AddTransient<TJob>();
        _services.AddSingleton(new JobRegistration(typeof(TJob), cronExpression));
        return this;
    }

    /// <summary>
    /// Switches Quartz to the clustered PostgreSQL job store, required when the service runs on several
    /// replicas: each firing runs on one replica only. Job data is serialized with System.Text.Json, each
    /// scheduler gets its own instance id (the host name and a random part), and the Quartz tables (<c>qrtz_*</c>) are
    /// created on start if they do not exist.
    /// </summary>
    /// <param name="connectionString">PostgreSQL connection string for the Quartz tables.</param>
    /// <param name="createSchema">
    /// <c>false</c> when the tables are created by migrations (the script is in the package README); Quartz
    /// then validates the schema on start.
    /// </param>
    public KotoSchedulingBuilder UseJobStore(string connectionString, bool createSchema = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        if (createSchema)
            _services.AddSingleton<IHostedService>(new QuartzSchema(connectionString));

        _services.AddQuartz(quartz =>
        {
            // Not AUTO: that is the host name plus the clock's ticks, the same for two schedulers started together.
            quartz.SchedulerId = $"{Environment.MachineName}-{Guid.NewGuid():N}";
            quartz.UsePersistentStore(store =>
            {
                store.UsePostgres(connectionString);
                store.UseSystemTextJsonSerializer();
                store.UseClustering();
                store.PerformSchemaValidation = true;
            });
        });

        return this;
    }
}
