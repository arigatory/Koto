using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Koto.Api.AspNetCore;

/// <summary>The request carries no credentials, or ones that were not accepted (HTTP 401).</summary>
public sealed record NotSignedIn() : Error("general.request.unauthorized", "Sign in to do this.");

/// <summary>The caller is signed in but may not do this (HTTP 403).</summary>
public sealed record NotAllowed() : Error("general.request.forbidden", "You are not allowed to do this.");

/// <summary>No endpoint answers at this address (HTTP 404).</summary>
public sealed record NoSuchRoute() : Error("general.route.not-found", "Nothing answers at this address.");

/// <summary>The address exists, the method does not (HTTP 405).</summary>
public sealed record MethodNotAllowed() : Error("general.method.not-allowed", "This address does not answer this method.");

/// <summary>The body is of a content type the endpoint does not read (HTTP 415).</summary>
public sealed record MediaTypeNotSupported() : Error("general.media-type.unsupported", "Send the body as application/json.");

/// <summary>Too many requests in too short a time (HTTP 429).</summary>
public sealed record TooManyRequests() : Error("general.request.rate-limited", "Too many requests; try again later.");

/// <summary>
/// The service cannot answer now (HTTP 503): an endpoint or a middleware answered 503 without a body — the rate
/// limiter does by default (<c>RateLimiterOptions.RejectionStatusCode</c>).
/// </summary>
public sealed record ServiceUnavailable() : Error("general.server.unavailable", "The service is unavailable; try again later.");

/// <summary>
/// Any other server failure an endpoint answered without a body (another 5xx: 501, 502, 504…). Its status is the one the
/// endpoint chose, carried in <c>details.status</c>; the classifier, which reads only the code, gives it 500.
/// </summary>
/// <param name="Status">The HTTP status the endpoint answered with.</param>
public sealed record ServerFailed(int Status) : Error("general.server.failed", "The server failed to answer.");

/// <summary>
/// Any other refusal the endpoint did not explain (another 4xx: 406, 408, 413…). Its status is the one the request was
/// refused with, carried in <c>details.status</c>; the classifier, which reads only the code, cannot know it.
/// </summary>
/// <param name="Status">The HTTP status the request was refused with.</param>
public sealed record RequestRefused(int Status) : Error("general.request.refused", "The request was refused.");

/// <summary>
/// The envelope for a failure no endpoint wrote: <c>UseStatusCodePages</c> calls it for a 4xx or 5xx response that has
/// no body yet — a 401 or 403 from authentication, a 404 of an unknown route, a 405, a 415, a 429 from the rate
/// limiter (429, or 503 <see cref="ServiceUnavailable"/> by its default). A <c>HEAD</c> request and a request the
/// client abandoned get no body.
/// </summary>
internal static class KotoStatusCodeResponse
{
    public static Task WriteAsync(StatusCodeContext context)
    {
        var httpContext = context.HttpContext;
        var status = httpContext.Response.StatusCode;
        if (status == KotoExceptionResponse.ClientClosedRequest || HttpMethods.IsHead(httpContext.Request.Method))
            return Task.CompletedTask;

        var error = ErrorFor(status);
        var envelope = Envelope.Fail([EnrichedError.From(error)], httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current);
        return httpContext.Response.WriteAsJsonAsync(envelope, httpContext.RequestAborted);
    }

    /// <summary>
    /// The error a bodiless answer with <paramref name="status"/> gets. Each code is one the classifier
    /// (<see cref="ErrorHttpStatus"/>) puts in this very status, except <see cref="RequestRefused"/> and
    /// <see cref="ServerFailed"/>: the code cannot tell their status, so they carry it in <c>details.status</c> and the
    /// classifier gives their class (400, 500).
    /// </summary>
    internal static Error ErrorFor(int status) => status switch
    {
        StatusCodes.Status401Unauthorized => new NotSignedIn(),
        StatusCodes.Status403Forbidden => new NotAllowed(),
        StatusCodes.Status404NotFound => new NoSuchRoute(),
        StatusCodes.Status405MethodNotAllowed => new MethodNotAllowed(),
        StatusCodes.Status415UnsupportedMediaType => new MediaTypeNotSupported(),
        StatusCodes.Status429TooManyRequests => new TooManyRequests(),
        StatusCodes.Status503ServiceUnavailable => new ServiceUnavailable(),
        StatusCodes.Status500InternalServerError => new ServerError(),
        > StatusCodes.Status500InternalServerError => new ServerFailed(status),
        _ => new RequestRefused(status),
    };
}
