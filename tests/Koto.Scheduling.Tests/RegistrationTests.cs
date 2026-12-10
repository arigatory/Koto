using AwesomeAssertions;
using Koto.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quartz;
using Quartz.Impl.Matchers;

namespace Koto.Scheduling.Tests;

public sealed class DigestJob(ILogger<ScheduledJobBase> logger) : ScheduledJobBase(logger)
{
    public override string JobId => "orders.send-daily-digest";
    public override Task ExecuteAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class SameIdJob(ILogger<ScheduledJobBase> logger) : ScheduledJobBase(logger)
{
    public override string JobId => "orders.send-daily-digest";
    public override Task ExecuteAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed class SyncProductsJob(ILogger<ScheduledJobBase> logger) : BatchJobBase<BatchJobBaseTests.Item>(logger)
{
    public override string JobId => "catalog.sync-products";

    protected override Task<IReadOnlyList<BatchJobBaseTests.Item>> FetchBatchAsync(BatchJobBaseTests.Item? after, int batchSize, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BatchJobBaseTests.Item>>([]);

    protected override Task ProcessItemAsync(BatchJobBaseTests.Item item, CancellationToken ct) => Task.CompletedTask;
}

public sealed class RegistrationTests
{
    [Fact]
    public async Task The_job_key_is_the_JobId()
    {
        using var host = TestHost.Create(s => s.AddKotoScheduling(b => b
            .AddJob<DigestJob>("0 0 8 * * ?")
            .AddJob<SyncProductsJob>("0 */15 * * * ?")));
        await host.StartAsync();

        var scheduler = await host.Services.GetRequiredService<ISchedulerFactory>().GetScheduler();
        var keys = await scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup());
        var triggers = await scheduler.GetTriggersOfJob(new JobKey("orders.send-daily-digest"));
        await host.StopAsync();

        keys.Select(k => k.Name).Should().BeEquivalentTo("orders.send-daily-digest", "catalog.sync-products");
        triggers.Should().ContainSingle().Which.Should().BeAssignableTo<ICronTrigger>()
            .Which.CronExpressionString.Should().Be("0 0 8 * * ?");
    }

    [Fact]
    public async Task Two_jobs_with_one_JobId_fail_the_start()
    {
        using var host = TestHost.Create(s => s.AddKotoScheduling(b => b
            .AddJob<DigestJob>("0 0 8 * * ?")
            .AddJob<SameIdJob>("0 0 9 * * ?")));

        var act = () => host.StartAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*same JobId*orders.send-daily-digest*");
    }

    [Fact]
    public void An_invalid_cron_expression_fails_the_registration()
    {
        var act = () => new ServiceCollection().AddKotoScheduling(b => b.AddJob<DigestJob>("every morning"));

        act.Should().Throw<ArgumentException>().WithMessage("*every morning*");
    }
}

internal static class TestHost
{
    /// <summary>
    /// A host whose logger factory is never disposed: Quartz keeps the first one it sees in a static,
    /// and every later host in the test process would log through a disposed factory.
    /// </summary>
    public static IHost Create(Action<IServiceCollection> configure) => Host.CreateDefaultBuilder()
        .ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerFactory>(Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
            configure(services);
        })
        .Build();
}

public sealed class InstanceIdTests
{
    // Quartz's AUTO id is the host name plus the clock's ticks: two schedulers started together in one process
    // (two hosts of one test) got the same id, and the cluster took them for one node.
    [Fact]
    public void Two_clustered_schedulers_of_one_process_get_their_own_instance_ids()
    {
        var ids = Enumerable.Range(0, 2).Select(_ =>
        {
            var services = new ServiceCollection();
            services.AddKotoScheduling(s => s.UseJobStore("Host=localhost;Database=quartz"));
            using var provider = services.BuildServiceProvider();
            return provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<QuartzOptions>>().Value["quartz.scheduler.instanceId"];
        }).ToArray();

        ids.Should().OnlyHaveUniqueItems().And.NotContain("AUTO").And.AllSatisfy(id => id.Should().StartWith(Environment.MachineName));
    }
}
