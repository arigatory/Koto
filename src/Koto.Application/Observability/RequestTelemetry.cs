using System.Diagnostics;
using System.Diagnostics.Metrics;
using Koto.Domain;

namespace Koto.Application;

/// <summary>Span and metrics of one dispatch through <see cref="CqrsDispatcher"/>.</summary>
internal static class RequestTelemetry
{
    private static readonly Counter<long> _requests = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.requests", unit: "{request}", description: "Commands and queries dispatched, by type and outcome.");

    private static readonly Histogram<double> _duration = KotoDiagnostics.Meter.CreateHistogram<double>(
        "koto.request.duration", unit: "s", description: "Time a command or query spent in the pipeline.");

    private static readonly Counter<long> _errors = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.errors", unit: "{error}", description: "Failed results, by the code of the first error.");

    public const string Command = "command";
    public const string Query = "query";

    public static Activity? Start(string kind, Type requestType)
    {
        var activity = KotoDiagnostics.ActivitySource.StartActivity(kind == Command ? "koto.command" : "koto.query");
        if (activity is null)
            return null;

        activity.DisplayName = requestType.Name;
        activity.SetTag(KotoDiagnostics.RequestTypeTag, requestType.FullName);
        return activity;
    }

    public static void Complete(Activity? activity, string kind, Type requestType, long startedAt, IResultBase result)
    {
        var code = result.IsFailure ? result.Errors[0].Code : null;
        var outcome = code is null ? "success" : "failure";

        if (activity is not null)
        {
            activity.SetTag(KotoDiagnostics.OutcomeTag, outcome);
            if (code is not null)
                activity.SetTag(KotoDiagnostics.ErrorCodeTag, code);
        }

        Record(kind, requestType, startedAt, outcome);
        if (code is not null && _errors.Enabled)
        {
            _errors.Add(1,
                new KeyValuePair<string, object?>(KotoDiagnostics.RequestTypeTag, requestType.FullName),
                new KeyValuePair<string, object?>(KotoDiagnostics.ErrorCodeTag, code));
        }
    }

    public static void Fail(Activity? activity, string kind, Type requestType, long startedAt, Exception exception)
    {
        if (activity is not null)
        {
            activity.SetTag(KotoDiagnostics.OutcomeTag, "exception");
            activity.SetTag("exception.type", exception.GetType().FullName);
            activity.SetStatus(ActivityStatusCode.Error, exception.Message);
        }

        Record(kind, requestType, startedAt, "exception");
    }

    private static void Record(string kind, Type requestType, long startedAt, string outcome)
    {
        var kindTag = new KeyValuePair<string, object?>("koto.request.kind", kind);
        var typeTag = new KeyValuePair<string, object?>(KotoDiagnostics.RequestTypeTag, requestType.FullName);
        var outcomeTag = new KeyValuePair<string, object?>(KotoDiagnostics.OutcomeTag, outcome);

        if (_requests.Enabled)
            _requests.Add(1, kindTag, typeTag, outcomeTag);
        if (_duration.Enabled)
            _duration.Record(Stopwatch.GetElapsedTime(startedAt).TotalSeconds, kindTag, typeTag, outcomeTag);
    }
}
