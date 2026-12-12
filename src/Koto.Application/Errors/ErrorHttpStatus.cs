namespace Koto.Application;

/// <summary>
/// The HTTP status class of an error, read from its code — the one classifier Koto has. The API answers with it
/// (<c>KotoApiOptions.StatusCodeFor</c>, after the service's own exact codes and rules) and the domain map
/// (<c>DomainMap</c> in Koto.Testing) prints it, so the map shows what the API answers.
/// <list type="bullet">
/// <item><description>the codes the library makes up by itself, exactly: <c>general.method.not-allowed</c> 405,
/// <c>general.media-type.unsupported</c> 415, <c>general.server.internal-error</c> 500, <c>general.server.unavailable</c>
/// 503; <c>general.server.failed</c> 500 (another 5xx, the status itself in <c>details.status</c>); the remote service's
/// failures <c>general.response.empty</c> and <c>general.remote.unknown-error</c> 502 — by the whole code, not its
/// ending, so a domain's <c>game.phase.not-allowed</c> stays a refusal;</description></item>
/// <item><description><c>*.not-found</c> 404; <c>*.already-*</c>, <c>*.conflict</c> 409;</description></item>
/// <item><description><c>*.unauthorized</c> 401; <c>*.forbidden</c> 403; <c>*.rate-limited</c> 429;</description></item>
/// <item><description><c>*.upstream-unavailable</c> 503, <c>*.upstream-timeout</c> 504, <c>*.upstream-failed</c> 502;</description></item>
/// <item><description><c>general.*</c>, <c>validation.*</c> — the request was not understood — 400;</description></item>
/// <item><description>anything else — a rule of the domain refused, a value object's included — the fallback, 422 by default.</description></item>
/// </list>
/// Only the code decides: an error bound to a request field (<c>ForField</c>) keeps the status of its code (ADR-026 §3.5,
/// revised 2026-12-11). The status is a class for infrastructure (retries, sign-in, alerts), not a second error code:
/// clients branch on the code.
/// </summary>
public static class ErrorHttpStatus
{
    /// <summary>422 Unprocessable Entity: the request was understood, and a rule refused it.</summary>
    public const int RuleViolation = 422;

    // The codes the library makes up by itself whose status no class below gives: the answers Koto.Api.AspNetCore
    // writes without an endpoint, and what Koto.Infrastructure.Http reads from a remote service that failed.
    private static readonly Dictionary<string, int> Exact = new(StringComparer.Ordinal)
    {
        ["general.method.not-allowed"] = 405,
        ["general.media-type.unsupported"] = 415,
        ["general.server.internal-error"] = 500,
        ["general.server.failed"] = 500,
        ["general.server.unavailable"] = 503,
        ["general.response.empty"] = 502,
        ["general.remote.unknown-error"] = 502,
    };

    /// <summary>The status for an error with <paramref name="code"/>.</summary>
    /// <param name="code">The error code.</param>
    /// <param name="fallback">The status of a code no class matches.</param>
    public static int Of(string code, int fallback = RuleViolation)
    {
        ArgumentNullException.ThrowIfNull(code);

        if (Exact.TryGetValue(code, out var exact)) return exact;
        if (code.EndsWith(".not-found", StringComparison.Ordinal)) return 404;
        if (code.Contains(".already-", StringComparison.Ordinal) || code.EndsWith(".conflict", StringComparison.Ordinal)) return 409;
        if (code.EndsWith(".unauthorized", StringComparison.Ordinal)) return 401;
        if (code.EndsWith(".forbidden", StringComparison.Ordinal)) return 403;
        if (code.EndsWith(".rate-limited", StringComparison.Ordinal)) return 429;
        if (code.EndsWith(".upstream-unavailable", StringComparison.Ordinal)) return 503;
        if (code.EndsWith(".upstream-timeout", StringComparison.Ordinal)) return 504;
        if (code.EndsWith(".upstream-failed", StringComparison.Ordinal)) return 502;
        if (code.StartsWith("general.", StringComparison.Ordinal) || code.StartsWith("validation.", StringComparison.Ordinal))
            return 400;
        return fallback;
    }
}
