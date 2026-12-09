namespace Koto.Testing.Inspection;

/// <summary>
/// The HTTP status Koto's API answers an error with by default — the rules of <c>KotoApiOptions.StatusCodeFor</c>
/// in Koto.Api.AspNetCore, repeated here so a test project needs no web packages. A test in Koto.Testing.Tests
/// keeps the two in step.
/// </summary>
internal static class HttpStatus
{
    /// <summary>The status for an error with <paramref name="code"/>; <paramref name="boundToField"/> when the handler named a request field.</summary>
    public static int Of(string code, bool boundToField)
    {
        if (code.EndsWith(".not-found", StringComparison.Ordinal)) return 404;
        if (code.Contains(".already-", StringComparison.Ordinal) || code.EndsWith(".conflict", StringComparison.Ordinal)) return 409;
        if (code.EndsWith(".unauthorized", StringComparison.Ordinal)) return 401;
        if (code.EndsWith(".forbidden", StringComparison.Ordinal)) return 403;
        if (code.StartsWith("general.", StringComparison.Ordinal) || code.StartsWith("validation.", StringComparison.Ordinal) || boundToField)
            return 400;
        return 422;
    }
}
