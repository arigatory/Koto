using Koto.Application;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Middleware;

/// <summary>
/// Wolverine middleware that puts <see cref="Envelope.CorrelationId"/> of the incoming message into
/// <see cref="CorrelationContext.Current"/> for the handler. <c>UseKotoKafka</c> adds it to every handler;
/// for other transports: <c>opts.Policies.AddMiddleware(typeof(CorrelationIdMiddleware))</c>.
/// </summary>
public static class CorrelationIdMiddleware
{
    /// <summary>
    /// Takes the correlation id of the incoming envelope, unless the handler runs inline inside a flow that already has
    /// one (<c>IMessageBus.InvokeAsync</c> from a request): Wolverine stamps such an envelope with the trace id, while
    /// the caller's id is the one the client knows. Synchronous, so the value flows into the handler.
    /// </summary>
    public static void Before(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        WolverineCorrelation.Adopt(envelope.CorrelationId);
    }
}
