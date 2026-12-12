using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Koto.Application;
using Microsoft.Extensions.Logging;

namespace Koto.Observability;

/// <summary>
/// Watches every <c>HttpClient</c> from <c>IHttpClientFactory</c> (the owner's decision A2, round 4): a call made while a
/// command holds its transaction, from its handler or from one of its domain event handlers, counts in
/// <c>koto.transaction.http_calls</c> and in the attempt's count that the slow transaction warning (event 1102)
/// reports, and is logged at <c>Warning</c> once a minute for a command, a method and a host. Registered by
/// <see cref="HostApplicationBuilderExtensions.AddKotoObservability"/>.
/// </summary>
internal sealed class OutgoingCallSensor
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(1);

    // Past this many keys, the ones warned about over a minute ago are forgotten.
    private const int MaxRemembered = 10_000;

    private static readonly Counter<long> Calls = KotoDiagnostics.Meter.CreateCounter<long>(
        "koto.transaction.http_calls", unit: "{call}",
        description: "Outgoing HTTP calls made while a command held its database transaction, by command, method and host.");

    private readonly ConcurrentDictionary<(Type Command, string Method, string Host), DateTimeOffset> _warned = new();
    private readonly ILogger _logger;
    private readonly TimeProvider _time;

    public OutgoingCallSensor(ILogger<OutgoingCallSensor> logger, TimeProvider time)
    {
        _logger = logger;
        _time = time;
    }

    /// <summary>Counts and reports <paramref name="request"/> when a command transaction is open in this flow.</summary>
    public void Observe(HttpRequestMessage request)
    {
        if (CommandTransaction.CountOutgoingCall() is not { } command)
            return;

        var method = request.Method.Method;
        var uri = request.RequestUri;
        Calls.Add(1,
            new KeyValuePair<string, object?>(KotoDiagnostics.RequestTypeTag, command.FullName),
            new KeyValuePair<string, object?>("http.request.method", method),
            new KeyValuePair<string, object?>("server.address", uri is { IsAbsoluteUri: true } ? uri.Host : null));

        // The query string is left out: it carries values (tokens, card numbers) that do not belong in a log.
        var address = uri switch
        {
            null => "(no address)",
            { IsAbsoluteUri: true } => $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}",
            _ => uri.OriginalString.Split('?', 2)[0],
        };
        // The owner's decision 11 (round 5): the key is the command, the method and the host. A path carries ids, and a key
        // with them would warn about every new id; the warning shows the path of the first call of the minute.
        var host = uri is { IsAbsoluteUri: true } ? $"{uri.Scheme}://{uri.Authority}" : address;
        if (ShouldWarn((command, method, host)))
            OutgoingCallLog.CallInsideTransaction(_logger, command.Name, method, address);
    }

    private bool ShouldWarn((Type Command, string Method, string Host) key)
    {
        var now = _time.GetUtcNow();
        while (true)
        {
            if (_warned.TryGetValue(key, out var last))
            {
                if (now - last < Quiet)
                    return false;
                if (_warned.TryUpdate(key, now, last))
                    return true;
            }
            else if (_warned.TryAdd(key, now))
            {
                if (_warned.Count > MaxRemembered)
                    Forget(now);
                return true;
            }
        }
    }

    // When most of the keys were warned about within the minute, all are forgotten: a scan on every new key
    // would cost more than a repeated warning.
    private void Forget(DateTimeOffset now)
    {
        foreach (var (key, last) in _warned)
        {
            if (now - last >= Quiet)
                _warned.TryRemove(key, out _);
        }

        if (_warned.Count > MaxRemembered / 2)
            _warned.Clear();
    }
}

/// <summary>The handler that <see cref="HostApplicationBuilderExtensions.AddKotoObservability"/> puts into every client.</summary>
internal sealed class OutgoingCallHandler(OutgoingCallSensor sensor) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        sensor.Observe(request);
        return base.SendAsync(request, cancellationToken);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        sensor.Observe(request);
        return base.Send(request, cancellationToken);
    }
}

internal static partial class OutgoingCallLog
{
    [LoggerMessage(EventId = 1110, Level = LogLevel.Warning,
        Message = "{Command} called {Method} {Address} while its transaction was open: the database connection stays taken " +
                  "until the answer comes, and the call is made again when the command repeats after a conflict. A call to " +
                  "another system belongs before or after the command. Logged once a minute for this command, method and host; " +
                  "koto.transaction.http_calls counts every call")]
    public static partial void CallInsideTransaction(ILogger logger, string command, string method, string address);
}
