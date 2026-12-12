namespace Koto.Domain;

/// <summary>
/// The base of what a command reports when every ending of it is worth committing — even one the client hears as a
/// refusal. A wrong password that still counts the attempt, a reused refresh token that still ends the session: the
/// command succeeds with an outcome, its changes commit, and the endpoint answers each outcome (a body, 204, or an
/// error) after the commit. An outcome itself never leaves the service.
/// <code>
/// public abstract record SignInOutcome : Outcome;
/// public sealed record SignedIn(TokenPair Tokens) : SignInOutcome;
/// public sealed record WrongPassword(int AttemptsLeft) : SignInOutcome;   // the counter is saved
/// </code>
/// Every concrete outcome is <c>sealed</c> and lives in the assembly of its base: that is how the compiler (KOTO009)
/// checks that an endpoint answers each of them.
/// </summary>
public abstract record Outcome
{
    /// <summary>
    /// The exception for an outcome an answer does not handle — the arm <c>_ => throw Outcome.Unanswered(outcome)</c>
    /// that closes a switch. The command has committed, so the client gets 500 and the log names the outcome.
    /// </summary>
    /// <param name="outcome">The outcome left without an answer.</param>
    public static InvalidOperationException Unanswered(Outcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return new InvalidOperationException(
            $"No answer for the outcome {outcome.GetType().Name}: the command has committed, but the endpoint does not " +
            "say what the client hears. Answer it in the endpoint's Answer method.");
    }
}
