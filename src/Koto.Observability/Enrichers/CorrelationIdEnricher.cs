using Koto.Application;
using Serilog.Core;
using Serilog.Events;

namespace Koto.Observability.Enrichers;

/// <summary>
/// Serilog enricher that adds a <c>CorrelationId</c> property to every log event: the value of
/// <see cref="CorrelationContext.Current"/> — the id of the current request or message, or the trace id.
/// No property is added when there is none.
/// </summary>
public sealed class CorrelationIdEnricher : ILogEventEnricher
{
    /// <inheritdoc/>
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(propertyFactory);

        if (CorrelationContext.Current is not { } correlationId)
            return;

        logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty("CorrelationId", correlationId));
    }
}
