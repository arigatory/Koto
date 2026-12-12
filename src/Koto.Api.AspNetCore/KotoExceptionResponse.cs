using System.Text.Json;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koto.Api.AspNetCore;

/// <summary>
/// The answer to an exception that escaped the endpoint. Exceptions are for the unexpected, so most become a 500
/// with <see cref="ServerError"/> (details stay in the log). The known exceptions are not faults of the server:
/// <list type="bullet">
/// <item>the client abandoned the request (<see cref="OperationCanceledException"/> while <c>RequestAborted</c>
/// is cancelled) — status 499, no body, not logged as an error;</item>
/// <item>an exception mapped with <see cref="KotoApiOptions.Map{TException}"/> — its catalog error with the status
/// the classifier gives the error's code;</item>
/// <item>a request body that could not be bound — 400 with what <see cref="KotoJson.ErrorsFor(JsonException)"/> says
/// (<c>general.value.is-required</c> per field, <see cref="RequestIsMalformed"/>); a route, query or header value of a
/// Minimal API endpoint that is missing or does not parse — 400 with <c>general.value.is-required</c> or
/// <see cref="RequestIsMalformed"/> bound to its field, read from the endpoint's parameters; any other unreadable
/// request (<see cref="BadHttpRequestException"/>) — its status with the error of that status (413
/// <see cref="RequestRefused"/>).</item>
/// </list>
/// </summary>
public static class KotoExceptionResponse
{
    /// <summary>The status recorded for a request the client abandoned (nginx's "client closed request").</summary>
    public const int ClientClosedRequest = 499;

    private const string LogCategory = "Koto.Api.Exceptions";

    /// <summary>Logs <paramref name="exception"/> at the level it deserves and writes the answer, unless the response has started.</summary>
    public static async Task WriteAsync(HttpContext httpContext, Exception exception, string? correlationId)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);
        var logger = httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(LogCategory) ?? NullLogger.Instance;

        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug("The client abandoned the request {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);
            if (!httpContext.Response.HasStarted)
                httpContext.Response.StatusCode = ClientClosedRequest;
            return;
        }

        var options = httpContext.GetKotoApiOptions();
        IReadOnlyList<EnrichedError> errors;
        int status;
        if (JsonFailure(exception) is { } json)
        {
            errors = KotoJson.ErrorsFor(json);
            status = StatusCodes.Status400BadRequest;
            logger.LogDebug(exception, "The request body could not be bound (CorrelationId: {CorrelationId})", correlationId);
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            // A value outside the body that is missing or does not parse, named by the endpoint's parameters; a
            // request refused for another reason (a body too large: 413) keeps its status and the error of that status.
            status = badRequest.StatusCode;
            errors = status == StatusCodes.Status400BadRequest
                ? KotoParameters.ErrorsFor(httpContext) ?? [EnrichedError.From(new RequestIsMalformed("The request could not be read."))]
                : [EnrichedError.From(KotoStatusCodeResponse.ErrorFor(status))];
            logger.LogDebug(exception, "The request could not be read (CorrelationId: {CorrelationId})", correlationId);
        }
        else if (options.ErrorFor(exception) is { } mapped)
        {
            errors = [EnrichedError.From(mapped)];
            status = options.StatusCodeFor(errors[0]);
            logger.LogInformation(exception, "{Exception} answered as {Code} (CorrelationId: {CorrelationId})",
                exception.GetType().Name, mapped.Code, correlationId);
        }
        else
        {
            errors = [EnrichedError.From(new ServerError())];
            status = StatusCodes.Status500InternalServerError;
            logger.LogError(exception, "Unhandled exception (CorrelationId: {CorrelationId})", correlationId);
        }

        if (httpContext.Response.HasStarted)
            return;
        var envelope = Envelope.Fail(errors, httpContext.GetKotoTimeProvider().GetUtcNow(), correlationId);
        httpContext.Response.StatusCode = status;
        await httpContext.Response.WriteAsJsonAsync(envelope, httpContext.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Every failure the endpoint did not write gets the envelope — for Minimal APIs and MVC (FastEndpoints hosts get
    /// it from <c>UseKotoApi()</c>); call it before <c>UseRouting()</c> and authentication:
    /// <list type="bullet">
    /// <item><c>UseExceptionHandler</c> answering with <see cref="WriteAsync"/>. The middleware's own error log is
    /// suppressed: Koto logs each exception once, at the level it deserves;</item>
    /// <item><c>UseStatusCodePages</c> for a 4xx or 5xx without a body: 401 <see cref="NotSignedIn"/>, 403
    /// <see cref="NotAllowed"/>, 404 <see cref="NoSuchRoute"/>, 405 <see cref="MethodNotAllowed"/>, 415
    /// <see cref="MediaTypeNotSupported"/>, 429 <see cref="TooManyRequests"/>, another 4xx <see cref="RequestRefused"/>,
    /// a 5xx <see cref="ServerError"/>. A <c>HEAD</c> request gets no body.</item>
    /// </list>
    /// The envelope carries <see cref="CorrelationContext.Current"/> — the library's one correlation id.
    /// </summary>
    public static IApplicationBuilder UseKotoErrorResponses(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseStatusCodePages(KotoStatusCodeResponse.WriteAsync);
        return app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // A mapped not-found answers 404; without this the middleware would rethrow it.
            AllowStatusCode404Response = true,
            SuppressDiagnosticsCallback = _ => true,
            ExceptionHandler = httpContext =>
                httpContext.Features.Get<IExceptionHandlerFeature>() is { } feature
                    ? WriteAsync(httpContext, feature.Error, CorrelationContext.Current)
                    : Task.CompletedTask,
        });
    }

    // Minimal APIs (ThrowOnBadRequest) wrap the serializer's exception in a BadHttpRequestException.
    private static JsonException? JsonFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is JsonException json)
                return json;
        }

        return null;
    }
}
