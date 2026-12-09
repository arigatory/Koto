using AwesomeAssertions;
using Koto.Application;
using Koto.Observability.Enrichers;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Koto.Observability.Tests;

public class CorrelationIdEnricherTests
{
    private sealed class CaptureSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private static (Serilog.Core.Logger Logger, CaptureSink Sink) Logger()
    {
        var sink = new CaptureSink();
        var logger = new LoggerConfiguration()
            .Enrich.With(new CorrelationIdEnricher())
            .WriteTo.Sink(sink)
            .CreateLogger();
        return (logger, sink);
    }

    // runtime I12: the default provider was () => null, so no log line had a correlation id unless wired by hand.
    [Fact]
    public void Every_line_carries_the_correlation_id_of_the_one_library_context()
    {
        var (logger, sink) = Logger();
        CorrelationContext.Current = "corr-abc";
        try
        {
            logger.Information("first");
            logger.Information("second");
        }
        finally
        {
            CorrelationContext.Current = null;
        }

        sink.Events.Should().HaveCount(2)
            .And.OnlyContain(e => e.Properties["CorrelationId"].ToString().Contains("corr-abc"));
    }

    [Fact]
    public void Without_a_correlation_id_there_is_no_property()
    {
        var (logger, sink) = Logger();
        CorrelationContext.Current = null;
        System.Diagnostics.Activity.Current = null;

        logger.Information("test");

        sink.Events.Should().ContainSingle().Which.Properties.Should().NotContainKey("CorrelationId");
    }
}
