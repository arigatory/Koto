using System.Diagnostics;
using AwesomeAssertions;

namespace Koto.Application.Tests.Observability;

public sealed class CorrelationContextTests
{
    [Fact]
    public async Task An_explicit_correlation_id_wins_and_flows_with_the_async_context()
    {
        CorrelationContext.Current = "corr-explicit";

        string? seen = null;
        await Task.Run(() => seen = CorrelationContext.Current);

        seen.Should().Be("corr-explicit");
        CorrelationContext.Current = null;
    }

    [Fact]
    public void Without_an_explicit_id_the_trace_of_the_current_activity_is_the_correlation()
    {
        CorrelationContext.Current = null;
        using var activity = new Activity("test").SetIdFormat(ActivityIdFormat.W3C).Start();

        CorrelationContext.Current.Should().Be(activity.TraceId.ToHexString());
    }

    [Fact]
    public void Without_an_id_or_an_activity_there_is_no_correlation()
    {
        CorrelationContext.Current = null;
        Activity.Current = null;

        CorrelationContext.Current.Should().BeNull();
    }

    [Fact]
    public void The_default_accessor_reads_the_one_context()
    {
        CorrelationContext.Current = "corr-accessor";

        new CorrelationIdAccessor().CorrelationId.Should().Be("corr-accessor");
        CorrelationContext.Current = null;
    }
}
