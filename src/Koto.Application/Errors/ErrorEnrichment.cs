using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// What a handler can add to a domain error on its way out: <c>ForField</c> (which request field caused
/// it), <c>Enrich&lt;TError&gt;</c> (a fuller typed error with data only the application has) and
/// <c>WithDetails</c> (optional extras). With nothing to add no call is needed — errors and results
/// convert implicitly into <see cref="AppResult{T}"/>.
/// </summary>
public static class ErrorEnrichment
{
    /// <summary>Binds the error to the request field named <paramref name="field"/>.</summary>
    public static EnrichedError ForField(this Error error, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return EnrichedError.From(error) with { Field = field };
    }

    /// <summary>Adds optional details (merged over existing ones; later keys win).</summary>
    public static EnrichedError WithDetails(this Error error, params (string Key, object? Value)[] details)
    {
        ArgumentNullException.ThrowIfNull(details);
        var enriched = EnrichedError.From(error);
        var merged = new Dictionary<string, object?>(enriched.Details, StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            merged[key] = value;
        }

        return enriched with { Details = merged };
    }

    /// <summary>Binds every error to the request field named <paramref name="field"/>.</summary>
    public static ErrorList<EnrichedError> ForField(this ErrorList<Error> errors, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(field);
        return errors.Select(e => e.ForField(field));
    }

    /// <summary>
    /// Replaces every <typeparamref name="TError"/> with the fuller error built by <paramref name="fuller"/>
    /// and passes the other errors on as they are:
    /// <code>
    /// if (joined.IsFailure)
    ///     return joined.Errors.Enrich&lt;MeetupFull&gt;(full =&gt; new MeetupFullWithAlternative(full, alternative.Id));
    /// </code>
    /// </summary>
    /// <typeparam name="TError">The domain error the handler knows more about.</typeparam>
    public static ErrorList<EnrichedError> Enrich<TError>(this ErrorList<Error> errors, Func<TError, EnrichedError> fuller)
        where TError : Error
    {
        ArgumentNullException.ThrowIfNull(fuller);
        return errors.Select(e => e is TError known ? fuller(known) : EnrichedError.From(e));
    }

    /// <summary>
    /// Binds all errors of a failed result to <paramref name="field"/> while keeping it a domain
    /// <see cref="Result{T}"/>, so several results can still be combined before they leave the handler.
    /// </summary>
    public static Result<T> ForField<T>(this Result<T> result, string field)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsSuccess
            ? result
            : Result<T>.Failure(result.Errors.ForField(field).Select(static e => (Error)e));
    }

    /// <summary>Binds all errors of a failed result to <paramref name="field"/> while keeping it a domain <see cref="Result"/>.</summary>
    public static Result ForField(this Result result, string field)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsSuccess
            ? result
            : Result.Failure(result.Errors.ForField(field).Select(static e => (Error)e));
    }
}
