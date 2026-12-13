using FastEndpoints;
using Koto.Api.AspNetCore;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Shared mapping from an <see cref="AppResult{T}"/> to the HTTP response (ADR-041): the result itself with 200, 204
/// without a body when there is no value (or the value is <see cref="NoBody"/>), or the Koto <see cref="Envelope{T}"/>
/// with the status chosen by <see cref="KotoApiOptions"/> on failure (all errors preserved, correlation id attached).
/// </summary>
internal static class EndpointResultExtensions
{
    /// <summary>Answers a result without a value: 204 on success, the envelope on failure.</summary>
    public static Task SendAppResultAsync(this IEndpoint endpoint, AppResult result, CancellationToken ct) =>
        result.IsSuccess
            ? endpoint.HttpContext.Response.SendNoContentAsync(ct)
            : SendRefusalAsync(endpoint, result.Errors, result.ResolveStatusCode(endpoint.HttpContext), ct);

    /// <summary>Answers a result: 200 with the value (204 for <see cref="NoBody"/>) on success, the envelope on failure.</summary>
    public static Task SendAppResultAsync<TResult>(this IEndpoint endpoint, AppResult<TResult> result, CancellationToken ct)
    {
        if (result.IsFailure)
            return SendRefusalAsync(endpoint, result.Errors, result.ResolveStatusCode(endpoint.HttpContext), ct);

        return result.Value switch
        {
            NoBody => endpoint.HttpContext.Response.SendNoContentAsync(ct),
            Outcome outcome => throw NotAnAnswer(endpoint, outcome),
            var value => endpoint.HttpContext.Response.SendAsync(value, cancellation: ct),
        };
    }

    /// <summary>
    /// Answers a query: as <see cref="SendAppResultAsync{TResult}"/>, and a success with a body answered to a GET is
    /// conditional (ADR-046): it carries an <c>ETag</c>, and a request that names it in <c>If-None-Match</c> gets 304
    /// without a body. <see cref="KotoApiOptions.ConditionalGet"/> and <see cref="NoConditionalGetAttribute"/> turn it off.
    /// </summary>
    public static Task SendQueryResultAsync<TResult>(this IEndpoint endpoint, AppResult<TResult> result, CancellationToken ct)
    {
        var httpContext = endpoint.HttpContext;
        return result.IsSuccess && result.Value is not (NoBody or Outcome) && ConditionalGet.AppliesTo(httpContext)
            ? ConditionalGet.SendAsync(httpContext, () => endpoint.SendAppResultAsync(result, ct))
            : endpoint.SendAppResultAsync(result, ct);
    }

    /// <summary>
    /// Runs the step after the command. The command has committed: an exception is logged as an error and the answer
    /// is sent all the same.
    /// </summary>
    public static async Task RunAfterAsync(this IEndpoint endpoint, Func<Task> after)
    {
        try
        {
            await after().ConfigureAwait(false);
        }
        catch (Exception exception) when (!endpoint.HttpContext.RequestAborted.IsCancellationRequested)
        {
            var logger = endpoint.HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(endpoint.GetType());
            logger?.LogError(
                exception,
                "{Endpoint}: the step after the command failed; the command has committed and its answer is sent as it is",
                endpoint.GetType().Name);
        }
    }

    // A success of the old form that carries an outcome would hand the client what only the service may see.
    private static InvalidOperationException NotAnAnswer(IEndpoint endpoint, Outcome outcome) =>
        new($"{endpoint.GetType().Name}: an outcome is not an answer, and {outcome.GetType().Name} would reach the client as it is. " +
            "Use CommandEndpoint<TCommand, TOutcome, TResult> and answer each outcome.");

    private static Task SendRefusalAsync(IEndpoint endpoint, IReadOnlyList<EnrichedError> errors, int status, CancellationToken ct)
    {
        var httpContext = endpoint.HttpContext;
        var envelope = Envelope.Fail(errors, httpContext.GetKotoTimeProvider().GetUtcNow(), CorrelationContext.Current);
        return httpContext.Response.SendAsync(envelope, status, cancellation: ct);
    }
}

/// <summary>What the steps around a command start from.</summary>
internal static class CommandSteps
{
    /// <summary>The check that lets the command through.</summary>
    public static readonly Task<AppResult> Passed = Task.FromResult(AppResult.Ok);
}
