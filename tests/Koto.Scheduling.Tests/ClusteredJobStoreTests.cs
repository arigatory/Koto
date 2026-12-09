using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;
using Testcontainers.PostgreSql;

namespace Koto.Scheduling.Tests;

public sealed class PostgresFixture : IAsyncLifetime
{
    public PostgreSqlContainer Container { get; } = new PostgreSqlBuilder("postgres:17-alpine").Build();
    public Task InitializeAsync() => Container.StartAsync();
    public Task DisposeAsync() => Container.DisposeAsync().AsTask();
}

public sealed class EverySecondJob(ILogger<ScheduledJobBase> logger) : ScheduledJobBase(logger)
{
    public static readonly ConcurrentQueue<(string Instance, DateTimeOffset FireTime)> Runs = new();

    public override string JobId => "tests.every-second";

    public override Task ExecuteAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class RunRecorder : IJobListener
{
    public string Name => "tests.run-recorder";

    public Task JobToBeExecuted(IJobExecutionContext context, CancellationToken ct = default) => Task.CompletedTask;
    public Task JobExecutionVetoed(IJobExecutionContext context, CancellationToken ct = default) => Task.CompletedTask;

    public Task JobWasExecuted(IJobExecutionContext context, JobExecutionException? jobException, CancellationToken ct = default)
    {
        if (context.ScheduledFireTimeUtc is { } fireTime)
            EverySecondJob.Runs.Enqueue((context.Scheduler.SchedulerInstanceId, fireTime));
        return Task.CompletedTask;
    }
}

public sealed class ClusteredJobStoreTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private IHost Node() => TestHost.Create(services =>
    {
        services.AddKotoScheduling(s => s.UseJobStore(postgres.Container.GetConnectionString()).AddJob<EverySecondJob>("* * * * * ?"));
        services.AddQuartz(q => q.AddJobListener<RunRecorder>());
    });

    [Fact]
    public async Task Two_schedulers_on_one_database_run_each_firing_once()
    {
        using var first = Node();
        using var second = Node();
        await first.StartAsync();
        await second.StartAsync();

        await Task.Delay(TimeSpan.FromSeconds(6));
        var schedulers = new[]
        {
            await first.Services.GetRequiredService<ISchedulerFactory>().GetScheduler(),
            await second.Services.GetRequiredService<ISchedulerFactory>().GetScheduler(),
        };
        var clustered = await Task.WhenAll(schedulers.Select(async s => (await s.GetMetaData()).JobStoreClustered));
        var jobKeys = await schedulers[0].GetJobKeys(Quartz.Impl.Matchers.GroupMatcher<JobKey>.AnyGroup());
        await first.StopAsync();
        await second.StopAsync();

        clustered.Should().AllBeEquivalentTo(true);
        schedulers.Select(s => s.SchedulerInstanceId).Should().OnlyHaveUniqueItems().And.NotContain("NON_CLUSTERED");
        jobKeys.Should().Equal(new JobKey("tests.every-second"));
        var runs = EverySecondJob.Runs.ToArray();
        runs.Should().HaveCountGreaterThanOrEqualTo(4);
        runs.Select(r => r.FireTime).Should().OnlyHaveUniqueItems("a clustered firing runs on one node only");
    }

    [Fact]
    public async Task Without_schema_creation_a_missing_schema_fails_the_start()
    {
        var empty = new Npgsql.NpgsqlConnectionStringBuilder(postgres.Container.GetConnectionString()) { Database = "no_quartz_tables" };
        await using (var admin = new Npgsql.NpgsqlConnection(postgres.Container.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new Npgsql.NpgsqlCommand("CREATE DATABASE no_quartz_tables", admin);
            await create.ExecuteNonQueryAsync();
        }

        using var node = TestHost.Create(services => services.AddKotoScheduling(s => s
            .UseJobStore(empty.ConnectionString, createSchema: false)
            .AddJob<DigestJob>("0 0 8 * * ?")));

        var act = () => node.StartAsync();

        (await act.Should().ThrowAsync<SchedulerException>()).WithMessage("*schema validation failed*");
    }
}
