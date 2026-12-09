using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Koto.Observability.Tests;

// runtime I12: only ASP.NET Core and HttpClient were subscribed; Koto had no spans or metrics of its own.
public sealed class TelemetrySourcesTests
{
    [Theory]
    [InlineData(KotoDiagnostics.Name)]
    [InlineData("Wolverine")]
    [InlineData("Npgsql")]
    [InlineData("Marten")]
    public void The_tracer_listens_to_the_library_messaging_and_database(string source)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddKotoObservability(o => o.ServiceName = "tests");
        using var host = builder.Build();
        _ = host.Services.GetRequiredService<TracerProvider>();

        new ActivitySource(source).HasListeners().Should().BeTrue();
    }

    [Theory]
    [InlineData(KotoDiagnostics.Name)]
    [InlineData("Wolverine:orders")]
    [InlineData("Npgsql")]
    [InlineData("Marten")]
    [InlineData("Microsoft.EntityFrameworkCore")]
    public void The_meter_provider_collects_the_library_messaging_and_database(string meterName)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddKotoObservability(o => o.ServiceName = "tests");
        using var host = builder.Build();
        _ = host.Services.GetRequiredService<MeterProvider>();

        using var meter = new Meter(meterName);
        meter.CreateCounter<long>("probe").Enabled.Should().BeTrue();
    }
}
