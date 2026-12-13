using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Maps <see cref="AppResult{T}"/> to MVC action results (ADR-041): on success the result itself with 200, or 204
/// without a body when there is no value; on failure the Koto <see cref="Envelope{T}"/> with the status chosen by
/// <see cref="KotoApiOptions"/>. A success with a body answered to a GET is conditional (ADR-046,
/// <see cref="KotoApiOptions.ConditionalGet"/>): in such a request the result is an <see cref="OkObjectResult"/> of a
/// derived type; outside a routed GET it is <see cref="OkObjectResult"/> itself.
/// </summary>
public static class ResultActionResultExtensions
{
    /// <summary>Maps a result: 200 with the value on success; on failure the classified status with <c>Envelope&lt;object?&gt;</c>.</summary>
    public static ActionResult<T> ToActionResult<T>(this AppResult<T> result, ControllerBase controller, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(controller);
        if (result.IsFailure)
            return Refusal(result.Errors, result.ResolveStatusCode(controller.HttpContext), controller, correlationId);
        switch (result.Value)
        {
            case NoBody:
                return controller.NoContent();
            case Outcome outcome:
                throw OutcomeAnswers.NotAnAnswer(outcome);
            default:
                // To a GET the body goes with an ETag, or not at all when the client has it (ADR-046).
                return controller.HttpContext is { } httpContext && ConditionalGet.AppliesTo(httpContext)
                    ? new ConditionalGet.OkActionResult(result.Value)
                    : controller.Ok(result.Value);
        }
    }

    /// <summary>
    /// Answers a command with an <see cref="Outcome"/>: <paramref name="answer"/> says what the client hears for each
    /// outcome (a value with 200, <see cref="NoBody"/> for 204, or an error); a refusal of the command is answered as it
    /// is. The compiler checks that the answer names every outcome (KOTO009).
    /// </summary>
    public static ActionResult<TResult> ToActionResult<TOutcome, TResult>(
        this AppResult<TOutcome> result, ControllerBase controller, Func<TOutcome, AppResult<TResult>> answer, string? correlationId = null)
        where TOutcome : Outcome
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(answer);
        return OutcomeAnswers.Answer(result, answer).ToActionResult(controller, correlationId);
    }

    /// <summary>Awaits a command with an <see cref="Outcome"/> and answers it — <c>.ToActionResultAsync(this, answer: Answer)</c>.</summary>
    public static async Task<ActionResult<TResult>> ToActionResultAsync<TOutcome, TResult>(
        this Task<AppResult<TOutcome>> pending, ControllerBase controller, Func<TOutcome, AppResult<TResult>> answer, string? correlationId = null)
        where TOutcome : Outcome
    {
        ArgumentNullException.ThrowIfNull(pending);
        var result = await pending.ConfigureAwait(false);
        return result.ToActionResult(controller, answer, correlationId);
    }

    /// <summary>Maps a result without a value: 204 without a body on success, the envelope on failure.</summary>
    public static IActionResult ToActionResult(this AppResult result, ControllerBase controller, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(controller);
        return result.IsSuccess
            ? controller.NoContent()
            : Refusal(result.Errors, result.ResolveStatusCode(controller.HttpContext), controller, correlationId);
    }

    /// <summary>Awaits a dispatch and maps the result — <c>(await dispatcher.SendAsync(cmd, ct)).ToActionResult(this)</c>.</summary>
    public static async Task<ActionResult<T>> ToActionResultAsync<T>(
        this Task<AppResult<T>> pending, ControllerBase controller, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var result = await pending.ConfigureAwait(false);
        return result.ToActionResult(controller, correlationId);
    }

    /// <summary>Awaits a dispatch without a value and maps the result.</summary>
    public static async Task<IActionResult> ToActionResultAsync(
        this Task<AppResult> pending, ControllerBase controller, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var result = await pending.ConfigureAwait(false);
        return result.ToActionResult(controller, correlationId);
    }

    private static ObjectResult Refusal(IReadOnlyList<EnrichedError> errors, int status, ControllerBase controller, string? correlationId) =>
        new(Envelope.Fail(errors, controller.HttpContext.GetKotoTimeProvider().GetUtcNow(), correlationId)) { StatusCode = status };
}
