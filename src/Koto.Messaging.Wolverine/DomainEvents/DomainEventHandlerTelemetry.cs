using System.Diagnostics.Metrics;
using Koto.Application;

namespace Koto.Messaging.Wolverine;

/// <summary>Metrics of <see cref="DomainEventHandler{TEvent}"/> on the library meter (<see cref="KotoDiagnostics.Meter"/>).</summary>
internal static class DomainEventHandlerTelemetry
{
    private static readonly Counter<long> _handled = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.domain_events.handled", unit: "{event}",
        description: "Domain events handed to Koto domain event handlers, by outcome (success, compensated, duplicate, in-progress, exception).");

    public static void Handled(string handler, string eventType, string outcome)
    {
        if (_handled.Enabled)
        {
            _handled.Add(1,
                new KeyValuePair<string, object?>("koto.handler", handler),
                new KeyValuePair<string, object?>("koto.event.type", eventType),
                new KeyValuePair<string, object?>(KotoDiagnostics.OutcomeTag, outcome));
        }
    }
}
