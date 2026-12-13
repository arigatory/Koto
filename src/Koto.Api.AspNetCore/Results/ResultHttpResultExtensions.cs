using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Http;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Maps <see cref="AppResult{T}"/> to Minimal API <see cref="IResult"/>s (ADR-041): on success the result itself with
/// 200, or 204 without a body when there is no value; on failure the Koto <see cref="Envelope{T}"/> with the status
/// chosen by <see cref="KotoApiOptions"/>. Only application results are accepted: the handler decides what leaves the
/// use case. A success with a body answered to a GET is conditional (ADR-046, <see cref="KotoApiOptions.ConditionalGet"/>):
/// it carries an <c>ETag</c>, and a request that names it in <c>If-None-Match</c> gets 304 without a body. In such a
/// request the result is a wrapper of <c>Ok&lt;T&gt;</c> with the same value and status (<see cref="IValueHttpResult{TValue}"/>,
/// <see cref="IStatusCodeHttpResult"/>); outside a routed GET it is <c>Ok&lt;T&gt;</c> itself.
/// </summary>
public static class ResultHttpResultExtensions
{
    /// <summary>Maps a result: 200 with the value on success; on failure the classified status with <c>Envelope&lt;object?&gt;</c>.</summary>
    public static IResult ToHttpResult<T>(this AppResult<T> result, HttpContext httpContext, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(httpContext);
        if (result.IsFailure)
            return Refusal(result.Errors, result.ResolveStatusCode(httpContext), httpContext, correlationId);
        switch (result.Value)
        {
            case NoBody:
                return TypedResults.NoContent();
            case Outcome outcome:
                throw OutcomeAnswers.NotAnAnswer(outcome);
            default:
                // To a GET the body goes with an ETag, or not at all when the client has it (ADR-046).
                var ok = TypedResults.Ok(result.Value);
                return ConditionalGet.AppliesTo(httpContext) ? new ConditionalGet.OkResult<T>(ok) : ok;
        }
    }

    /// <summary>
    /// Answers a command with an <see cref="Outcome"/>: <paramref name="answer"/> says what the client hears for each
    /// outcome (a value with 200, <see cref="NoBody"/> for 204, or an error); a refusal of the command is answered as it
    /// is. The compiler checks that the answer names every outcome (KOTO009).
    /// </summary>
    public static IResult ToHttpResult<TOutcome, TResult>(
        this AppResult<TOutcome> result, HttpContext httpContext, Func<TOutcome, AppResult<TResult>> answer, string? correlationId = null)
        where TOutcome : Outcome
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(answer);
        return OutcomeAnswers.Answer(result, answer).ToHttpResult(httpContext, correlationId);
    }

    /// <summary>Maps a result without a value: 204 without a body on success, the envelope on failure.</summary>
    public static IResult ToHttpResult(this AppResult result, HttpContext httpContext, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(httpContext);
        return result.IsSuccess
            ? TypedResults.NoContent()
            : Refusal(result.Errors, result.ResolveStatusCode(httpContext), httpContext, correlationId);
    }

    private static IResult Refusal(IReadOnlyList<EnrichedError> errors, int status, HttpContext httpContext, string? correlationId) =>
        TypedResults.Json(Envelope.Fail(errors, httpContext.GetKotoTimeProvider().GetUtcNow(), correlationId), statusCode: status);

    /// <summary>Awaits a dispatch and maps the result — <c>dispatcher.SendAsync(cmd, ct).ToHttpResultAsync(ctx)</c>.</summary>
    public static async Task<IResult> ToHttpResultAsync<T>(
        this Task<AppResult<T>> pending, HttpContext httpContext, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var result = await pending.ConfigureAwait(false);
        return result.ToHttpResult(httpContext, correlationId);
    }

    /// <summary>
    /// Awaits a command with an <see cref="Outcome"/> and answers it —
    /// <c>dispatcher.SendAsync(command, ct).ToHttpResultAsync(ctx, answer: Answer)</c>.
    /// </summary>
    public static async Task<IResult> ToHttpResultAsync<TOutcome, TResult>(
        this Task<AppResult<TOutcome>> pending, HttpContext httpContext, Func<TOutcome, AppResult<TResult>> answer, string? correlationId = null)
        where TOutcome : Outcome
    {
        ArgumentNullException.ThrowIfNull(pending);
        var result = await pending.ConfigureAwait(false);
        return result.ToHttpResult(httpContext, answer, correlationId);
    }

    /// <summary>Awaits a dispatch without a value and maps the result.</summary>
    public static async Task<IResult> ToHttpResultAsync(
        this Task<AppResult> pending, HttpContext httpContext, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var result = await pending.ConfigureAwait(false);
        return result.ToHttpResult(httpContext, correlationId);
    }

    /// <summary>
    /// The HTTP status for <paramref name="result"/>: 200 on success (204 for <see cref="NoBody"/>); on failure the
    /// <see cref="EnrichmentGuard"/> runs and <see cref="KotoApiOptions"/> classifies the first error.
    /// </summary>
    public static int ResolveStatusCode<T>(this AppResult<T> result, HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(httpContext);
        if (result.IsSuccess)
            return result.Value is NoBody ? StatusCodes.Status204NoContent : StatusCodes.Status200OK;
        httpContext.GetEnrichmentGuard()?.Check(result.Errors);
        return httpContext.GetKotoApiOptions().StatusCodeFor(result.FirstError);
    }

    /// <summary>
    /// The HTTP status for a result without a value: 204 on success; on failure the
    /// <see cref="EnrichmentGuard"/> runs and <see cref="KotoApiOptions"/> classifies the first error.
    /// </summary>
    public static int ResolveStatusCode(this AppResult result, HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(httpContext);
        if (result.IsSuccess)
            return StatusCodes.Status204NoContent;
        httpContext.GetEnrichmentGuard()?.Check(result.Errors);
        return httpContext.GetKotoApiOptions().StatusCodeFor(result.FirstError);
    }
}
