using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;

namespace Koto.Api.AspNetCore;

/// <summary>How <see cref="EnrichmentGuard"/> reacts when an error reaches the API without its fuller typed form.</summary>
public enum EnrichmentGuardMode
{
    /// <summary>Do not check.</summary>
    Off,

    /// <summary>Log a warning and send the response as is (default outside Development).</summary>
    Warn,

    /// <summary>Throw <see cref="InvalidOperationException"/> (default in Development and tests).</summary>
    Throw,
}

/// <summary>
/// HTTP-layer options: the coarse error → status classifier and the enrichment guard mode.
/// The status is a class for infrastructure (retries, auth flows, alerting), not a second error code:
/// exact code → custom rules → <see cref="ErrorHttpStatus"/>: the library's own answers by their whole code
/// (<c>general.method.not-allowed</c> 405, <c>general.media-type.unsupported</c> 415, <c>general.server.internal-error</c>
/// and <c>general.server.failed</c> 500, <c>general.server.unavailable</c> 503, <c>general.response.empty</c> and
/// <c>general.remote.unknown-error</c> 502), then the classes (<c>*.not-found</c> 404, <c>*.already-*</c> /
/// <c>*.conflict</c> 409, <c>*.unauthorized</c> 401, <c>*.forbidden</c> 403, <c>*.rate-limited</c> 429,
/// <c>*.upstream-*</c> 503/504/502, <c>general.*</c> / <c>validation.*</c> 400; a field does not change the status)
/// → <see cref="FallbackStatusCode"/> (422). For several errors the first one decides.
/// </summary>
public sealed class KotoApiOptions
{
    private readonly Dictionary<string, int> _exact = new(StringComparer.Ordinal);
    private readonly List<Func<Error, int?>> _rules = [];
    private readonly Dictionary<Type, Func<Exception, Error>> _exceptions = [];

    /// <summary>
    /// Status for business errors not matched by any rule. Defaults to 422 Unprocessable Entity:
    /// a failed result is a client-visible rule violation, never a server fault (500 is reserved for exceptions).
    /// </summary>
    public int FallbackStatusCode { get; set; } = StatusCodes.Status422UnprocessableEntity;

    /// <summary><see cref="EnrichmentGuard"/> mode; <c>null</c> means Throw in Development, Warn elsewhere.</summary>
    public EnrichmentGuardMode? EnrichmentGuard { get; set; }

    /// <summary>
    /// The conditional GET (ADR-046), on by default: a success with a body answered to a GET carries a weak
    /// <c>ETag</c> computed from the body and <c>Cache-Control: private, no-cache</c>, and a request whose
    /// <c>If-None-Match</c> names that tag is answered <c>304 Not Modified</c> without a body. <c>false</c> turns it off
    /// for the service; <see cref="NoConditionalGetAttribute"/> turns it off for one endpoint.
    /// </summary>
    public bool ConditionalGet { get; set; } = true;

    /// <summary>Maps an exact error code (highest priority), e.g. <c>Map("payments.gateway.failed", 502)</c>.</summary>
    public KotoApiOptions Map(string exactCode, int statusCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(exactCode);
        _exact[exactCode] = statusCode;
        return this;
    }

    /// <summary>Adds a custom rule evaluated before the built-in classifier; later rules win, e.g. <c>Map(e =&gt; e.Code.StartsWith("billing.", StringComparison.Ordinal) ? 402 : null)</c>.</summary>
    public KotoApiOptions Map(Func<Error, int?> rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        _rules.Insert(0, rule);
        return this;
    }

    /// <summary>
    /// Answers an exception of <typeparamref name="TException"/> (or a type derived from it) with an error of the
    /// catalog instead of a 500: <c>Map&lt;DbUpdateConcurrencyException&gt;(_ =&gt; new AggregateConflict(Attempts: 1))</c>.
    /// The status comes from the error's code, like for any other error (<c>*.conflict</c> → 409); the exception is
    /// logged at Information, not as a fault. The most specific mapped type wins. Exceptions stay for the
    /// unexpected: map only what a client can act on.
    /// </summary>
    public KotoApiOptions Map<TException>(Func<TException, Error> toError)
        where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(toError);
        _exceptions[typeof(TException)] = exception => toError((TException)exception);
        return this;
    }

    /// <summary>The error <paramref name="exception"/> is mapped to (<see cref="Map{TException}"/>), or <c>null</c> when it is unexpected.</summary>
    public Error? ErrorFor(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var type = exception.GetType(); type is not null && type != typeof(object); type = type.BaseType)
        {
            if (_exceptions.TryGetValue(type, out var toError))
                return toError(exception);
        }

        return null;
    }

    /// <summary>Resolves the HTTP status code for <paramref name="error"/>.</summary>
    public int StatusCodeFor(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);

        if (_exact.TryGetValue(error.Code, out var exact))
            return exact;

        foreach (var rule in _rules)
        {
            if (rule(error) is { } fromRule)
                return fromRule;
        }

        return ErrorHttpStatus.Of(error.Code, FallbackStatusCode);
    }

    /// <summary>Resolves the status for a failure with several errors: the first error decides.</summary>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public int StatusCodeFor(IReadOnlyList<Error> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
            throw new ArgumentException("At least one error is required.", nameof(errors));
        return StatusCodeFor(errors[0]);
    }
}
