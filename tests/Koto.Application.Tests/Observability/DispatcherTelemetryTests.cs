using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests.Observability;

[CollectionDefinition(nameof(TelemetryCollection), DisableParallelization = true)]
public sealed class TelemetryCollection;

[Collection(nameof(TelemetryCollection))]
public sealed class DispatcherTelemetryTests
{
    private sealed record ShipParcel(bool Fail) : ICommand;
    private sealed record CountParcels : IQuery<int>;

    private sealed class ShipParcelHandler : ICommandHandler<ShipParcel>
    {
        public Task<AppResult> HandleAsync(ShipParcel command, CancellationToken ct = default) =>
            Task.FromResult(command.Fail
                ? (AppResult)new TestError("parcels.parcel.too-heavy", "Too heavy")
                : AppResult.Ok);
    }

    private sealed class CountParcelsHandler : IQueryHandler<CountParcels, int>
    {
        public Task<AppResult<int>> HandleAsync(CountParcels query, CancellationToken ct = default) =>
            throw new InvalidOperationException("boom");
    }

    private static ICqrsDispatcher Dispatcher() => new ServiceCollection()
        .AddScoped<ICqrsDispatcher, CqrsDispatcher>()
        .AddScoped<ICommandHandler<ShipParcel>, ShipParcelHandler>()
        .AddScoped<IQueryHandler<CountParcels, int>, CountParcelsHandler>()
        .BuildServiceProvider()
        .GetRequiredService<ICqrsDispatcher>();

    private static (List<Activity> Spans, ActivityListener Listener) ListenToSpans()
    {
        var spans = new List<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == KotoDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (spans) spans.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);
        return (spans, listener);
    }

    [Fact]
    public async Task A_command_gets_a_span_with_its_type_and_outcome()
    {
        var (spans, listener) = ListenToSpans();
        using (listener)
            _ = await Dispatcher().SendAsync(new ShipParcel(Fail: false));

        var span = spans.Should().ContainSingle(s => s.DisplayName == nameof(ShipParcel)).Subject;
        span.OperationName.Should().Be("koto.command");
        span.GetTagItem("koto.request.type").Should().Be(typeof(ShipParcel).FullName);
        span.GetTagItem("koto.outcome").Should().Be("success");
        span.GetTagItem("error.code").Should().BeNull();
    }

    [Fact]
    public async Task A_failed_command_carries_the_first_error_code()
    {
        var (spans, listener) = ListenToSpans();
        using (listener)
            _ = await Dispatcher().SendAsync(new ShipParcel(Fail: true));

        var span = spans.Should().ContainSingle(s => s.DisplayName == nameof(ShipParcel)).Subject;
        span.GetTagItem("koto.outcome").Should().Be("failure");
        span.GetTagItem("error.code").Should().Be("parcels.parcel.too-heavy");
    }

    [Fact]
    public async Task A_query_that_throws_is_an_error_span()
    {
        var (spans, listener) = ListenToSpans();
        using (listener)
        {
            var act = () => Dispatcher().QueryAsync(new CountParcels());
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        var span = spans.Should().ContainSingle(s => s.DisplayName == nameof(CountParcels)).Subject;
        span.OperationName.Should().Be("koto.query");
        span.GetTagItem("koto.outcome").Should().Be("exception");
        span.Status.Should().Be(ActivityStatusCode.Error);
    }

    [Fact]
    public async Task Requests_and_errors_are_counted_by_type_and_code()
    {
        var measurements = new List<(string Instrument, long Value, Dictionary<string, object?> Tags)>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == KotoDiagnostics.Name) l.EnableMeasurementEvents(instrument);
            },
        };
        meters.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (measurements)
                measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value)));
        });
        meters.Start();

        var dispatcher = Dispatcher();
        _ = await dispatcher.SendAsync(new ShipParcel(Fail: false));
        _ = await dispatcher.SendAsync(new ShipParcel(Fail: true));

        var ours = measurements.Where(m => Equals(m.Tags.GetValueOrDefault("koto.request.type"), typeof(ShipParcel).FullName)).ToList();
        ours.Where(m => m.Instrument == "koto.requests").Select(m => m.Tags["koto.outcome"])
            .Should().BeEquivalentTo(["success", "failure"]);
        ours.Should().ContainSingle(m => m.Instrument == "koto.errors")
            .Which.Tags["error.code"].Should().Be("parcels.parcel.too-heavy");
    }
}
