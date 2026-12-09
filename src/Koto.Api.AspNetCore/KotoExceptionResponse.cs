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
/// <item>a request body that failed strict binding (<see cref="KotoJson"/>) — 400 with
/// <c>general.value.is-required</c> per field; any other unreadable request (<see cref="BadHttpRequestException"/>)
/// — its status with <see cref="RequestIsMalformed"/>.</item>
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
        if (MissingValues(exception) is { } missing)
        {
            errors = missing;
            status = StatusCodes.Status400BadRequest;
            logger.LogDebug(exception, "The request body is missing required values (CorrelationId: {CorrelationId})", correlationId);
        }
        else if (exception is BadHttpRequestException badRequest)
        {
            errors = [EnrichedError.From(new RequestIsMalformed("The request could not be read."))];
            status = badRequest.StatusCode;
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
    /// <c>UseExceptionHandler</c> answering with <see cref="WriteAsync"/> — for Minimal APIs and MVC (FastEndpoints
    /// hosts get it from <c>UseKotoApi()</c>). The middleware's own error log is suppressed: Koto logs each
    /// exception once, at the level it deserves.
    /// </summary>
    public static IApplicationBuilder UseKotoExceptionHandler(this IApplicationBuilder app) =>
        app.UseKotoExceptionHandler(_ => null);

    /// <summary>The same, with the correlation id of the request taken from <paramref name="correlationId"/>.</summary>
    public static IApplicationBuilder UseKotoExceptionHandler(this IApplicationBuilder app, Func<HttpContext, string?> correlationId)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(correlationId);
        return app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // A mapped not-found answers 404; without this the middleware would rethrow it.
            AllowStatusCode404Response = true,
            SuppressDiagnosticsCallback = _ => true,
            ExceptionHandler = httpContext =>
                httpContext.Features.Get<IExceptionHandlerFeature>() is { } feature
                    ? WriteAsync(httpContext, feature.Error, correlationId(httpContext))
                    : Task.CompletedTask,
        });
    }

    // Minimal APIs (ThrowOnBadRequest) wrap the serializer's exception in a BadHttpRequestException.
    private static IReadOnlyList<EnrichedError>? MissingValues(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is JsonException json)
                return KotoJson.MissingValues(json);
        }

        return null;
    }
}
