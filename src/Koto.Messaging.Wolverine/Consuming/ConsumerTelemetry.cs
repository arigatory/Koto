using System.Diagnostics.Metrics;
using Koto.Application;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>Consumer metrics on the library meter (<see cref="KotoDiagnostics.Meter"/>).</summary>
internal static class ConsumerTelemetry
{
    private static readonly Counter<long> _consumed = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.messages.consumed", unit: "{message}", description: "Integration events handed to consumers, by outcome.");

    private static readonly Counter<long> _duplicates = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.messages.duplicates", unit: "{message}", description: "Copies skipped by deduplication.");

    public static void Consumed(string consumer, string eventType, string outcome)
    {
        if (_consumed.Enabled)
        {
            _consumed.Add(1,
                new KeyValuePair<string, object?>("koto.consumer", consumer),
                new KeyValuePair<string, object?>("koto.event.type", eventType),
                new KeyValuePair<string, object?>(KotoDiagnostics.OutcomeTag, outcome));
        }
    }

    public static void Duplicate(string consumer, string eventType)
    {
        if (_duplicates.Enabled)
        {
            _duplicates.Add(1,
                new KeyValuePair<string, object?>("koto.consumer", consumer),
                new KeyValuePair<string, object?>("koto.event.type", eventType));
        }
    }
}
