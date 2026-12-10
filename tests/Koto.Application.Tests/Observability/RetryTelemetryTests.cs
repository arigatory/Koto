using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests.Observability;

/// <summary>
/// A command repeated after a lost race is one request with a visible repeat (review N8): one <c>koto.requests</c>,
/// a <c>koto.conflict</c> event on its span, <c>koto.attempts</c> and the <c>koto.conflicts</c> counter.
/// </summary>
[Collection(nameof(TelemetryCollection))]
public sealed class RetryTelemetryTests
{
    private sealed record Bump(int Conflicts) : ICommand;

    private sealed class Runs
    {
        public int Count;
    }

    private sealed class BumpHandler(Runs runs) : ICommandHandler<Bump>
    {
        public Task<AppResult> HandleAsync(Bump command, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref runs.Count) <= command.Conflicts)
                throw new DBConcurrencyException("row changed");
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class Uow : IUnitOfWork
    {
        public bool HasActiveTransaction { get; private set; }
        public Task BeginTransactionAsync(CancellationToken ct = default) { HasActiveTransaction = true; return Task.CompletedTask; }
        public Task CommitAsync(CancellationToken ct = default) { HasActiveTransaction = false; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct = default) { HasActiveTransaction = false; return Task.CompletedTask; }
    }

    private static async Task<AppResult> SendAsync(Bump command, int maxAttempts = 3)
    {
        var services = new ServiceCollection();
        services.AddSingleton<Runs>();
        services.AddScoped<IUnitOfWork, Uow>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<Bump>, BumpHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    private sealed class Recorded : IDisposable
    {
        private readonly MeterListener _meters = new();
        private readonly ActivityListener _spans;

        public ConcurrentQueue<(string Instrument, long Value, Dictionary<string, object?> Tags)> Measurements { get; } = new();
        public ConcurrentQueue<Activity> Spans { get; } = new();

        public Recorded()
        {
            _meters.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == KotoDiagnostics.Name)
                    listener.EnableMeasurementEvents(instrument);
            };
            _meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                Measurements.Enqueue((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
            _meters.Start();
            _spans = new ActivityListener
            {
                ShouldListenTo = s => s.Name == KotoDiagnostics.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Spans.Enqueue,
            };
            ActivitySource.AddActivityListener(_spans);
        }

        public IEnumerable<(string Instrument, long Value, Dictionary<string, object?> Tags)> Of(string instrument) =>
            Measurements.Where(m => m.Instrument == instrument
                && Equals(m.Tags.GetValueOrDefault(KotoDiagnostics.RequestTypeTag), typeof(Bump).FullName));

        public void Dispose()
        {
            _meters.Dispose();
            _spans.Dispose();
        }
    }

    [Fact]
    public async Task A_repeated_command_is_one_request_whose_span_shows_the_lost_race()
    {
        using var recorded = new Recorded();

        (await SendAsync(new Bump(Conflicts: 1))).IsSuccess.Should().BeTrue();

        recorded.Of("koto.requests").Should().ContainSingle().Which.Tags["koto.outcome"].Should().Be("success");
        recorded.Of("koto.conflicts").Should().ContainSingle().Which.Tags["koto.conflict.outcome"].Should().Be("retried");
        var span = recorded.Spans.Should().ContainSingle(s => s.DisplayName == nameof(Bump)).Subject;
        span.GetTagItem("koto.attempts").Should().Be(2);
        span.Events.Should().ContainSingle(e => e.Name == "koto.conflict")
            .Which.Tags.Should().Contain(new KeyValuePair<string, object?>("koto.conflict.outcome", "retried"));
    }

    [Fact]
    public async Task A_command_that_runs_out_of_attempts_counts_each_lost_race_and_gives_up_once()
    {
        using var recorded = new Recorded();

        var result = await SendAsync(new Bump(Conflicts: 5), maxAttempts: 2);

        result.FirstError.Code.Should().Be("general.aggregate.conflict");
        recorded.Of("koto.requests").Should().ContainSingle().Which.Tags["koto.outcome"].Should().Be("failure");
        recorded.Of("koto.conflicts").Select(m => m.Tags["koto.conflict.outcome"]).Should().Equal("retried", "gave-up");
        var span = recorded.Spans.Should().ContainSingle(s => s.DisplayName == nameof(Bump)).Subject;
        span.GetTagItem("koto.attempts").Should().Be(2);
        span.Events.Count(e => e.Name == "koto.conflict").Should().Be(2);
    }

    [Fact]
    public async Task A_command_that_wins_at_once_has_no_attempts_tag()
    {
        using var recorded = new Recorded();

        (await SendAsync(new Bump(Conflicts: 0))).IsSuccess.Should().BeTrue();

        recorded.Of("koto.conflicts").Should().BeEmpty();
        recorded.Spans.Should().ContainSingle(s => s.DisplayName == nameof(Bump)).Which.GetTagItem("koto.attempts").Should().BeNull();
    }
}
