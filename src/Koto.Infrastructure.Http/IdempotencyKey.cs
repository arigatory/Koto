namespace Koto.Infrastructure.Http;

/// <summary>
/// The <c>Idempotency-Key</c> request header. The standard resilience of <c>AddServiceHttpClient</c> retries
/// the safe methods (GET, HEAD, OPTIONS, TRACE); POST, PUT, PATCH and DELETE are retried only when the request
/// carries this header, because only then can the receiving side recognise the repeat and apply it once.
/// </summary>
public static class IdempotencyKey
{
    /// <summary>The header name.</summary>
    public const string HeaderName = "Idempotency-Key";

    /// <summary>
    /// Marks the request as safe to repeat: the same <paramref name="key"/> on every attempt, chosen by the
    /// caller from the operation it performs (for example the id of the payment being charged).
    /// </summary>
    /// <returns>The same request, for chaining.</returns>
    public static HttpRequestMessage WithIdempotencyKey(this HttpRequestMessage request, string key)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        request.Headers.Remove(HeaderName);
        request.Headers.Add(HeaderName, key);
        return request;
    }

    internal static bool IsRepeatable(HttpRequestMessage? request) =>
        request is not null
        && (request.Method == HttpMethod.Get
            || request.Method == HttpMethod.Head
            || request.Method == HttpMethod.Options
            || request.Method == HttpMethod.Trace
            || request.Headers.Contains(HeaderName));
}
