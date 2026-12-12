using Koto.Domain;

namespace Koto.Infrastructure.Http;

/// <summary>
/// Errors for HTTP calls to other services that end without a Koto envelope: a bare error status or a
/// transport failure. Codes of remote outages end in <c>.upstream-unavailable</c> (503),
/// <c>.upstream-timeout</c> (504), <c>.upstream-failed</c> (502) and <c>.rate-limited</c> (429), so the
/// caller's API reports them as a dependency problem the client may retry, not as its own 400.
/// </summary>
public static class HttpErrors
{
    /// <summary>The remote resource was not found (404).</summary>
    public sealed record ResourceNotFound() : Error("general.resource.not-found", "The requested resource was not found.");

    /// <summary>The remote service reported a conflict (409).</summary>
    public sealed record ResourceConflict() : Error("general.resource.conflict", "A conflict occurred.");

    /// <summary>
    /// The remote service reported success but sent no result where one was expected: a failure of the dependency (502),
    /// not of the caller's request.
    /// </summary>
    public sealed record ResponseEmpty() : Error("general.response.empty", "The remote service returned an empty result.");

    /// <summary>
    /// The remote service could not be reached or refused the load: a 503 response, a connection failure
    /// or an open circuit breaker. <paramref name="StatusCode"/> is <c>null</c> when no response arrived.
    /// </summary>
    /// <param name="StatusCode">The HTTP status code, when a response arrived.</param>
    public sealed record UpstreamUnavailable(int? StatusCode)
        : Error("general.remote.upstream-unavailable", "The remote service is unavailable.");

    /// <summary>The remote service did not answer in time: the resilience timeout fired, or it answered 408/504.</summary>
    /// <param name="StatusCode">The HTTP status code, when a response arrived.</param>
    public sealed record UpstreamTimeout(int? StatusCode)
        : Error("general.remote.upstream-timeout", "The remote service did not answer in time.");

    /// <summary>
    /// The remote service failed or refused the call: a 5xx other than 503/504, a 400/422 without a Koto envelope, or a
    /// status the client does not expect (401, 403, 3xx, …). The response body stays out of the message.
    /// </summary>
    /// <param name="StatusCode">The HTTP status code.</param>
    public sealed record UpstreamFailed(int StatusCode)
        : Error("general.remote.upstream-failed", $"The remote service responded with HTTP {StatusCode}.");

    /// <summary>The remote service limits the rate of calls (429).</summary>
    /// <param name="RetryAfterSeconds">The remote <c>Retry-After</c>, in seconds, when sent.</param>
    public sealed record RateLimited(int? RetryAfterSeconds)
        : Error("general.remote.rate-limited", "The remote service limits the rate of calls.");
}
