# Koto.Observability

One-liner observability setup for Koto microservices.

## What's included

- **Serilog** — structured logs with console sink (dev) + OTLP sink (prod)
- **OpenTelemetry Traces** — ASP.NET Core, HttpClient, Koto (`koto.command` / `koto.query` spans with type, outcome and
  first error code), Wolverine (handlers, sends, Kafka), Npgsql (SQL of EF Core, Marten, the outbox), Marten → OTLP
- **OpenTelemetry Metrics** — ASP.NET Core, .NET runtime, Koto (`koto.requests`, `koto.request.duration`, `koto.errors`
  by `error.code`, `koto.messages.consumed`, `koto.messages.duplicates`), Wolverine, Npgsql, Marten, EF Core → OTLP
- **Outgoing calls inside a command transaction** — every `HttpClient` from `IHttpClientFactory` (typed and named
  clients included) is watched: a call made while a command holds its transaction, from its handler or from one of its
  domain event handlers, counts in `koto.transaction.http_calls` (by command, method and host) and in the slow
  transaction warning (`TransactionBehavior[1102]`), and is logged at `Warning` (event 1110: the command, the method and
  the address without the query) once a minute for a command, a method and a host. Calls outside a command say nothing
- **CorrelationIdEnricher** — adds `CorrelationId` (Koto.Application `CorrelationContext`: the request's
  `X-Correlation-ID`, the incoming message's correlation id, or the trace id) to every Serilog event

Wolverine, Npgsql, Marten and EF Core are subscribed by name: the package references none of them.

## Setup

```csharp
// Program.cs
builder.AddKotoObservability(opts =>
{
    opts.ServiceName = "orders-service";
});
// The correlation id needs no wiring: Koto's HTTP middleware and Wolverine consumers fill CorrelationContext.
```

## Environment variables

| Variable | Default | Purpose |
|---|---|---|
| `OTEL_SERVICE_NAME` | `"unknown-service"` | OTel resource service name |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `"http://localhost:4317"` | OTLP collector endpoint |
| `KOTO_LOG_LEVEL` | `"Information"` | Minimum Serilog log level |

## EF Core instrumentation

SQL of EF Core on PostgreSQL is traced by Npgsql. For EF-level spans `OpenTelemetry.Instrumentation.EntityFrameworkCore`
(no stable release yet) can be added by hand:

```csharp
// in WithTracing:
tracing.AddEntityFrameworkCoreInstrumentation();
```

## The SQL lines of EF Core

EF Core logs every command at `Information` (category `Microsoft.EntityFrameworkCore.Database.Command`).
`AddKotoObservability` installs Serilog, so the `Logging:LogLevel` settings do not apply to that category; move the line
down in EF Core itself:

```csharp
// using Microsoft.EntityFrameworkCore.Diagnostics;
builder.Services.AddKotoEFCore<OrderDbContext>(o => o
    .UseNpgsql(connectionString)
    .ConfigureWarnings(w => w.Log((RelationalEventId.CommandExecuted, LogLevel.Debug))));
```

## The retry lines of the HTTP client

In an outage of another service `AddServiceHttpClient` writes Polly lines (category `Polly`) for every attempt, retry
and circuit event — `Warning`, `Error`, and `Information` with a stack trace for a call the open circuit rejected — and
they drown the lines a person must see. `Logging:LogLevel` does not apply
here either; lower their severity in Polly:

```csharp
// using Polly.Telemetry;
builder.Services.Configure<TelemetryOptions>(o => o.SeverityProvider = _ => ResilienceEventSeverity.Debug);
```

The call's own result still says that it failed.

## Upgrading from 0.5.0-preview.9

`ObservabilityOptions.CorrelationIdProvider` is gone: the enricher reads `Koto.Application.CorrelationContext.Current`.
Delete the `opts.CorrelationIdProvider = …` line. Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).
