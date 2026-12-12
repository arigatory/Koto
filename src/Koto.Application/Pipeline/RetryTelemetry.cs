using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Koto.Application;

/// <summary>
/// What <see cref="TransactionBehavior{TRequest,TResponse}"/> tells about lost races: an event on the request's span,
/// the <c>koto.conflicts</c> counter and the <c>koto.attempts</c> tag. The repeat stays inside the request, so
/// <c>koto.requests</c> counts it once.
/// </summary>
internal static class RetryTelemetry
{
    /// <summary>Span tag: how many times the handler ran (set when it ran more than once).</summary>
    public const string AttemptsTag = "koto.attempts";

    /// <summary>Span event and metric tag value names.</summary>
    public const string ConflictEvent = "koto.conflict";

    private const string OutcomeTag = "koto.conflict.outcome";

    private static readonly Counter<long> _conflicts = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.conflicts", unit: "{conflict}",
        description: "Write conflicts commands lost, by type and outcome: retried (the command ran again) or gave-up.");

    public static void Conflict(Activity? span, Type requestType, int attempt, bool givingUp, Exception exception)
    {
        var outcome = givingUp ? "gave-up" : "retried";
        span?.AddEvent(new ActivityEvent(ConflictEvent, tags: new ActivityTagsCollection
        {
            ["koto.attempt"] = attempt,
            [OutcomeTag] = outcome,
            ["exception.type"] = exception.GetType().FullName,
        }));

        if (_conflicts.Enabled)
        {
            _conflicts.Add(1,
                new KeyValuePair<string, object?>(KotoDiagnostics.RequestTypeTag, requestType.FullName),
                new KeyValuePair<string, object?>(OutcomeTag, outcome));
        }
    }

    public static void Attempts(Activity? span, int attempts)
    {
        if (attempts > 1)
            span?.SetTag(AttemptsTag, attempts);
    }
}

/// <summary>
/// How long each attempt of a command held its transaction (<c>koto.transaction.duration</c>, by type and outcome:
/// <c>committed</c> / <c>rolled-back</c>). A connection is taken from the pool for exactly this long.
/// </summary>
internal static class TransactionTelemetry
{
    public const string Committed = "committed";
    public const string RolledBack = "rolled-back";

    private static readonly Histogram<double> _duration = KotoDiagnostics.Meter.CreateHistogram<double>(
        "koto.transaction.duration", unit: "s",
        description: "How long an attempt of a command held its database transaction, by type and outcome.");

    public static void Held(Type requestType, TimeSpan held, string outcome)
    {
        if (_duration.Enabled)
        {
            _duration.Record(held.TotalSeconds,
                new KeyValuePair<string, object?>(KotoDiagnostics.RequestTypeTag, requestType.FullName),
                new KeyValuePair<string, object?>("koto.transaction.outcome", outcome));
        }
    }
}
