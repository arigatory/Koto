using System.Diagnostics;

namespace Koto.Application;

/// <summary>
/// The correlation id of the work in progress — one for the whole library. The HTTP middleware
/// (<c>Koto.Api.FastEndpoints</c>) and the Wolverine middleware and consumers
/// (<c>Koto.Messaging.Wolverine</c>) set it; the response envelope, logs, outgoing HTTP calls and
/// outgoing Kafka messages read it.
/// </summary>
/// <remarks>
/// When nothing set it explicitly, the trace id of <see cref="Activity.Current"/> is the correlation id,
/// so logs and traces of the same request share one key.
/// </remarks>
public static class CorrelationContext
{
    private static readonly AsyncLocal<string?> _explicit = new();

    /// <summary>
    /// The correlation id for the current async flow: the explicitly set value, otherwise the trace id
    /// of the current activity, otherwise <c>null</c>. Set it at the edge of the service (request, message).
    /// </summary>
    public static string? Current
    {
        // RootId is the W3C trace id (or the root of a hierarchical id): the same key Wolverine uses.
        get => _explicit.Value ?? Activity.Current?.RootId;
        set => _explicit.Value = value;
    }

    /// <summary>
    /// <c>true</c> when an edge (a request, a message) set the correlation id in this async flow, <c>false</c> when
    /// <see cref="Current"/> is only the trace id. A handler invoked inline keeps the caller's explicit id.
    /// </summary>
    public static bool IsSet => _explicit.Value is not null;
}
