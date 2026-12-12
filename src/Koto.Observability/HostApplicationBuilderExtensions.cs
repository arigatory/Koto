using Koto.Application;
using Koto.Observability.Enrichers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Sinks.OpenTelemetry;

namespace Koto.Observability;

/// <summary>Extension methods for <see cref="IHostApplicationBuilder"/>.</summary>
public static class HostApplicationBuilderExtensions
{
    // By name, without package references: a service that does not use Marten or Wolverine pays nothing.
    private static readonly string[] TracingSources = [KotoDiagnostics.Name, "Wolverine", "Npgsql", "Marten"];

    // Wolverine names its meter "Wolverine:<service name>".
    private static readonly string[] Meters =
        [KotoDiagnostics.Name, "Wolverine:*", "Npgsql", "Marten", "Microsoft.EntityFrameworkCore"];

    /// <summary>
    /// Configures Serilog (structured logging with OTLP sink, every line with the correlation id of
    /// <see cref="CorrelationContext"/>) and OpenTelemetry (traces + metrics with OTLP exporter) in a single call.
    /// </summary>
    /// <remarks>
    /// Environment variables:
    /// <list type="bullet">
    ///   <item><c>OTEL_SERVICE_NAME</c> — service name for OTel resource</item>
    ///   <item><c>OTEL_EXPORTER_OTLP_ENDPOINT</c> — OTLP collector endpoint (default: http://localhost:4317)</item>
    ///   <item><c>KOTO_LOG_LEVEL</c> — minimum Serilog log level (default: Information)</item>
    /// </list>
    /// Traces: ASP.NET Core, HttpClient, Koto (<c>koto.command</c> / <c>koto.query</c>), Wolverine (handlers, sends,
    /// Kafka), Npgsql (SQL of EF Core, Marten and the outbox) and Marten. Metrics: the same plus .NET runtime and EF Core.
    /// The libraries are subscribed by name: nothing is referenced, an absent library costs nothing.
    /// <para>
    /// Every <c>HttpClient</c> from <c>IHttpClientFactory</c> is watched for calls made while a command holds its
    /// transaction (from its handler or its domain event handlers): each counts in <c>koto.transaction.http_calls</c>
    /// and in the slow transaction warning (event 1102), and a <c>Warning</c> (event 1110) names the command, the method
    /// and the address without the query, once a minute for a command, a method and a host.
    /// </para>
    /// </remarks>
    public static IHostApplicationBuilder AddKotoObservability(
        this IHostApplicationBuilder builder,
        Action<ObservabilityOptions>? configure = null)
    {
        var opts = new ObservabilityOptions();
        configure?.Invoke(opts);

        ConfigureSerilog(builder, opts);
        ConfigureOpenTelemetry(builder, opts);
        WatchOutgoingCalls(builder.Services);

        return builder;
    }

    // Every client from IHttpClientFactory, the typed and named ones of the service included, gets the sensor first in
    // its chain, so a call counts once however many times a resilience handler repeats it.
    private static void WatchOutgoingCalls(IServiceCollection services)
    {
        if (services.Any(s => s.ServiceType == typeof(OutgoingCallSensor)))
            return;

        services.WatchOutgoingCalls();
        services.AddSingleton(sp => new OutgoingCallSensor(
            sp.GetRequiredService<ILogger<OutgoingCallSensor>>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.ConfigureHttpClientDefaults(http =>
            http.AddHttpMessageHandler(sp => new OutgoingCallHandler(sp.GetRequiredService<OutgoingCallSensor>())));
    }

    private static void ConfigureSerilog(IHostApplicationBuilder builder, ObservabilityOptions opts)
    {
        builder.Services.AddSerilog(loggerConfig =>
        {
            loggerConfig
                .MinimumLevel.Is(opts.MinimumLevel)
                .Enrich.WithMachineName()
                .Enrich.WithEnvironmentName()
                .Enrich.With(new CorrelationIdEnricher())
                .WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}" +
                                    "{NewLine}{Exception}")
                .WriteTo.OpenTelemetry(otlp =>
                {
                    otlp.Endpoint = opts.OtlpEndpoint;
                    otlp.Protocol = OtlpProtocol.Grpc;
                    otlp.ResourceAttributes = new Dictionary<string, object>
                    {
                        ["service.name"] = opts.ServiceName
                    };
                });
        });
    }

    private static void ConfigureOpenTelemetry(IHostApplicationBuilder builder, ObservabilityOptions opts)
    {
        builder.Services
            .AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(opts.ServiceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddSource(TracingSources)
                .AddOtlpExporter(otlp => otlp.Endpoint = new Uri(opts.OtlpEndpoint)))
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddRuntimeInstrumentation()
                .AddMeter(Meters)
                .AddOtlpExporter(otlp => otlp.Endpoint = new Uri(opts.OtlpEndpoint)));
    }
}
