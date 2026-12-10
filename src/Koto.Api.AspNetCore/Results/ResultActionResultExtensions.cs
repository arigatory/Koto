using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Maps <see cref="AppResult{T}"/> to MVC action results (ADR-041): on success the result itself with 200, or 204
/// without a body when there is no value; on failure the Koto <see cref="Envelope{T}"/> with the status chosen by
/// <see cref="KotoApiOptions"/>.
/// </summary>
public static class ResultActionResultExtensions
{
    /// <summary>Maps a result: 200 with the value on success; on failure the classified status with <c>Envelope&lt;object?&gt;</c>.</summary>
    public static ActionResult<T> ToActionResult<T>(this AppResult<T> result, ControllerBase controller, string? correlationId = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(controller);
        return result.IsSuccess
            ? controller.Ok(result.Value)
            : Refusal(result.Errors, result.ResolveStatusCode(controller.HttpContext), controller, correlationId);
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
