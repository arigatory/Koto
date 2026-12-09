using System.Diagnostics;
using Koto.Application;
using Microsoft.AspNetCore.Http;

namespace Koto.Api.FastEndpoints.Middleware;

/// <summary>
/// ASP.NET Core middleware that propagates the <c>X-Correlation-ID</c> header. Takes the header of the request, or, when
/// there is none, the trace id of the request (so logs, traces and the response share one key); stores it in
/// <see cref="CorrelationContext.Current"/> — the one context of the library, read by the envelope, the logs, outgoing
/// HTTP calls and outgoing messages — and echoes it in the response header.
/// Register via <c>app.UseKotoApi()</c>.
/// </summary>
public sealed class CorrelationIdMiddleware : IMiddleware
{
    private const string HeaderName = "X-Correlation-ID";

    /// <inheritdoc/>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var correlationId = context.Request.Headers[HeaderName].FirstOrDefault()
            ?? CorrelationContext.Current
            ?? Guid.NewGuid().ToString("N");

        CorrelationContext.Current = correlationId;
        Activity.Current?.SetTag("koto.correlation_id", correlationId);
        context.Response.Headers[HeaderName] = correlationId;

        await next(context).ConfigureAwait(false);
    }
}
