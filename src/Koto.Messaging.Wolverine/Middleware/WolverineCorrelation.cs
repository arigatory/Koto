using Koto.Application;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Middleware;

/// <summary>Moves the correlation id between <see cref="CorrelationContext"/> and Wolverine envelopes.</summary>
internal static class WolverineCorrelation
{
    /// <summary>
    /// On the way in: the incoming id becomes the current one, unless this async flow already has an explicit id —
    /// a handler invoked inline from a request keeps the request's id (Wolverine stamps that envelope with the trace id).
    /// </summary>
    public static void Adopt(string? incoming)
    {
        if (!CorrelationContext.IsSet)
            CorrelationContext.Current = incoming;
    }

    /// <summary>
    /// On the way out (<c>SendAsync</c> / <c>PublishAsync</c>): an explicit id of the current flow replaces Wolverine's
    /// default (the trace id when the bus was created), so a message sent from a request carries the request's id.
    /// </summary>
    public sealed class OutgoingRule : IEnvelopeRule
    {
        public void Modify(Envelope envelope)
        {
            if (CorrelationContext.IsSet)
                envelope.CorrelationId = CorrelationContext.Current;
        }
    }
}
