namespace Koto.Api.AspNetCore;

/// <summary>
/// The answer to an outcome that has nothing to tell but "done": a success answers 204 without a body. Only the
/// answer of a command with an outcome uses it; a command without a value already answers 204.
/// <code>
/// protected override AppResult&lt;NoBody&gt; Answer(RequestOtpOutcome outcome) => outcome switch
/// {
///     OtpSent => NoBody.Value,
///     TooSoon soon => new OtpRequestedTooSoon(soon.RetryAfter),
///     _ => throw Outcome.Unanswered(outcome),
/// };
/// </code>
/// </summary>
public sealed record NoBody
{
    private NoBody()
    {
    }

    /// <summary>The only value.</summary>
    public static NoBody Value { get; } = new();
}
