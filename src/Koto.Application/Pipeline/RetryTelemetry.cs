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
