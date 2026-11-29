namespace Koto.Domain;

/// <summary>
/// Former stand-in for "no value" in <c>Result&lt;Unit&gt;</c> / <c>AppResult&lt;Unit&gt;</c>. Replaced by the results
/// without a type argument (ADR-027); kept for the 0.5 line so the compiler points at every place to migrate.
/// </summary>
[Obsolete(
    "Unit is gone: declare the operation as Result (domain) or AppResult / Task<AppResult> (handler) without a type " +
    "argument and return Result.Ok / AppResult.Ok. See docs/migrations/0.4-to-0.5.md.",
    error: true)]
public readonly struct Unit
{
    /// <summary>The singleton unit value.</summary>
    public static readonly Unit Value = default;
}
