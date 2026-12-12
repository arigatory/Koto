using Koto.Application;
using Koto.Domain;

namespace Koto.Api.AspNetCore;

/// <summary>How an outcome becomes an answer, the same for Minimal API and MVC.</summary>
internal static class OutcomeAnswers
{
    public static AppResult<TResult> Answer<TOutcome, TResult>(AppResult<TOutcome> result, Func<TOutcome, AppResult<TResult>> answer)
        where TOutcome : Outcome =>
        result.IsSuccess ? answer(result.Value) : AppResult<TResult>.Failure(result.Errors);

    // A success that carries an outcome would hand the client what only the service may see.
    public static InvalidOperationException NotAnAnswer(Outcome outcome) =>
        new($"An outcome is not an answer: {outcome.GetType().Name} would reach the client as it is. Answer each outcome: " +
            ".ToHttpResultAsync(httpContext, answer: …) or .ToActionResultAsync(this, answer: …).");
}
