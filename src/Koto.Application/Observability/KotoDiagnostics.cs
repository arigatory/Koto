using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Koto.Application;

/// <summary>
/// The library's own telemetry: one <see cref="ActivitySource"/> and one <see cref="Meter"/>, both named
/// <c>"Koto"</c>. <c>AddKotoObservability</c> subscribes to them; with another OpenTelemetry setup call
/// <c>AddSource(KotoDiagnostics.Name)</c> and <c>AddMeter(KotoDiagnostics.Name)</c>.
/// </summary>
/// <remarks>
/// Spans: <c>koto.command</c> and <c>koto.query</c> per dispatch (display name — the request type), with tags
/// <c>koto.request.type</c>, <c>koto.outcome</c> (<c>success</c> / <c>failure</c> / <c>exception</c>) and
/// <c>error.code</c> (the first error). Metrics: <c>koto.requests</c>, <c>koto.request.duration</c>,
/// <c>koto.errors</c> (by <c>error.code</c>), <c>koto.conflicts</c> (write conflicts a command lost, by
/// <c>koto.conflict.outcome</c>: <c>retried</c> / <c>gave-up</c>; the span of a repeated command carries a
/// <c>koto.conflict</c> event per lost race and <c>koto.attempts</c>), <c>koto.transaction.duration</c> (how long each
/// attempt of a command held its transaction, by <c>koto.transaction.outcome</c>: <c>committed</c> / <c>rolled-back</c>;
/// the span of a command whose commit handled domain events carries <c>koto.domain_events.rounds</c> and
/// <c>koto.domain_events.handlers</c>), <c>koto.messages.consumed</c> and <c>koto.messages.duplicates</c>
/// (deduplication skips, <c>Koto.Messaging.Wolverine</c>).
/// </remarks>
public static class KotoDiagnostics
{
    /// <summary>The name of the activity source and of the meter: <c>"Koto"</c>.</summary>
    public const string Name = "Koto";

    /// <summary>Spans of the library.</summary>
    public static ActivitySource ActivitySource { get; } = new(Name);

    /// <summary>Metrics of the library.</summary>
    public static Meter Meter { get; } = new(Name);

    /// <summary>Tag: the full name of the command, query, event or consumer type.</summary>
    public const string RequestTypeTag = "koto.request.type";

    /// <summary>Tag: <c>success</c>, <c>failure</c> (a failed result) or <c>exception</c>.</summary>
    public const string OutcomeTag = "koto.outcome";

    /// <summary>Tag: the code of the first error (OpenTelemetry semantic convention <c>error.code</c>).</summary>
    public const string ErrorCodeTag = "error.code";
}
