using FastEndpoints;
using Koto.Api.AspNetCore;
using Koto.Application;
using Koto.Domain;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Shared mapping from a dispatched <see cref="AppResult{T}"/> to the HTTP response (ADR-041): the result itself with
/// 200, 204 without a body when there is no value, or the Koto <see cref="Envelope{T}"/> with the status chosen by
/// <see cref="KotoApiOptions"/> on failure (all errors preserved, correlation id attached).
/// </summary>
internal static class EndpointResultExtensions
{
    /// <summary>Awaits a void-command dispatch: 204 on success, the envelope on failure.</summary>
    public static async Task SendDispatchAsync(this IEndpoint endpoint, Task<AppResult> pending, CancellationToken ct)
    {
        var result = await pending.ConfigureAwait(false);
        var response = endpoint.HttpContext.Response;
        if (result.IsSuccess)
            await response.SendNoContentAsync(ct).ConfigureAwait(false);
        else
            await SendRefusalAsync(endpoint, result.Errors, result.ResolveStatusCode(endpoint.HttpContext), ct).ConfigureAwait(false);
    }

    /// <summary>Awaits a result-bearing dispatch: 200 with the value on success, the envelope on failure.</summary>
    public static async Task SendDispatchAsync<TResult>(this IEndpoint endpoint, Task<AppResult<TResult>> pending, CancellationToken ct)
    {
        var result = await pending.ConfigureAwait(false);
        if (result.IsSuccess)
            await endpoint.HttpContext.Response.SendAsync(result.Value, cancellation: ct).ConfigureAwait(false);
        else
            await SendRefusalAsync(endpoint, result.Errors, result.ResolveStatusCode(endpoint.HttpContext), ct).ConfigureAwait(false);
    }

    private static Task SendRefusalAsync(IEndpoint endpoint, IReadOnlyList<EnrichedError> errors, int status, CancellationToken ct)
    {
        var httpContext = endpoint.HttpContext;
        var envelope = Envelope.Fail(errors, httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current);
        return httpContext.Response.SendAsync(envelope, status, cancellation: ct);
    }
}
