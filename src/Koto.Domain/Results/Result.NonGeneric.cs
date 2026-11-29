namespace Koto.Domain;

/// <summary>
/// Outcome of a domain operation that returns no value: either <see cref="Ok"/> or one or more
/// <see cref="Error"/>s. Return <c>Result.Ok</c> on success; an <see cref="Error"/> or an
/// <see cref="ErrorList{TError}"/> converts implicitly into a failure:
/// <code>
/// public Result Cancel(string reason)
/// {
///     if (IsCancelled) return new OrderAlreadyCancelled(Id);
///
///     Status = OrderStatus.Cancelled;
///     return Result.Ok;
/// }
/// </code>
/// The type also hosts the helpers that work across results: <c>Combine</c>, <c>Sequence</c>, <c>Traverse</c>.
/// </summary>
public sealed partial class Result : IResultBase
{
    private readonly ErrorList<Error> _errors;

    private Result(ErrorList<Error> errors) => _errors = errors;

    /// <summary>The successful result.</summary>
    public static Result Ok { get; } = new(default);

    /// <summary><c>true</c> when the operation succeeded.</summary>
    public bool IsSuccess => _errors.Count == 0;

    /// <summary><c>true</c> when the operation failed.</summary>
    public bool IsFailure => !IsSuccess;

    /// <summary>
    /// The first error — the headline of the failure. Throws <see cref="InvalidOperationException"/> on
    /// success. To propagate a failure use <see cref="Errors"/>.
    /// </summary>
    public Error FirstError => IsFailure
        ? _errors[0]
        : throw new InvalidOperationException("Cannot access FirstError on a successful result.");

    /// <summary>All errors of a failed result; empty on success.</summary>
    public ErrorList<Error> Errors => _errors;

    IReadOnlyList<Error> IResultBase.Errors => _errors;

    /// <summary>The successful result; the same instance as <see cref="Ok"/>.</summary>
    public static Result Success() => Ok;

    /// <summary>Creates a failed result wrapping <paramref name="error"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <c>null</c>.</exception>
    public static Result Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new((ErrorList<Error>)error);
    }

    /// <summary>Creates a failed result carrying all of <paramref name="errors"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="errors"/> (or an element) is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static Result Failure(IEnumerable<Error> errors) => Failure(new ErrorList<Error>(errors));

    /// <summary>Creates a failed result carrying all of <paramref name="errors"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static Result Failure(ErrorList<Error> errors)
    {
        if (errors.Count == 0)
            throw new ArgumentException(
                "A failed result requires at least one error. Did you return the Errors of a successful result?",
                nameof(errors));
        return new(errors);
    }

    /// <summary>Implicitly wraps an error in a failed result.</summary>
    public static implicit operator Result(Error error) => Failure(error);

    /// <summary>Implicitly wraps a non-empty error list in a failed result (<c>return other.Errors;</c>).</summary>
    public static implicit operator Result(ErrorList<Error> errors) => Failure(errors);

    /// <summary>Projects the result to a single value by providing handlers for both cases.</summary>
    public TResult Match<TResult>(Func<TResult> onSuccess, Func<ErrorList<Error>, TResult> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);
        return IsSuccess ? onSuccess() : onFailure(_errors);
    }

    /// <summary>Async version of <see cref="Match{TResult}"/> where both handlers are asynchronous.</summary>
    public Task<TResult> MatchAsync<TResult>(Func<Task<TResult>> onSuccess, Func<ErrorList<Error>, Task<TResult>> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);
        return IsSuccess ? onSuccess() : onFailure(_errors);
    }

    /// <summary>Async version of <see cref="Match{TResult}"/> where only the success handler is asynchronous.</summary>
    public Task<TResult> MatchAsync<TResult>(Func<Task<TResult>> onSuccess, Func<ErrorList<Error>, TResult> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);
        return IsSuccess ? onSuccess() : Task.FromResult(onFailure(_errors));
    }

    /// <summary>
    /// Combines two results: success with a tuple of both values when both succeed,
    /// otherwise a failure aggregating ALL errors from both (not just the first).
    /// </summary>
    public static Result<(T1, T2)> Combine<T1, T2>(Result<T1> r1, Result<T2> r2)
    {
        ArgumentNullException.ThrowIfNull(r1);
        ArgumentNullException.ThrowIfNull(r2);
        return r1.IsSuccess && r2.IsSuccess
            ? Result<(T1, T2)>.Success((r1.Value, r2.Value))
            : Result<(T1, T2)>.Failure(CollectErrors(r1, r2));
    }

    /// <summary>
    /// Combines three results: success with a tuple of all values when all succeed,
    /// otherwise a failure aggregating ALL errors.
    /// </summary>
    public static Result<(T1, T2, T3)> Combine<T1, T2, T3>(Result<T1> r1, Result<T2> r2, Result<T3> r3)
    {
        ArgumentNullException.ThrowIfNull(r1);
        ArgumentNullException.ThrowIfNull(r2);
        ArgumentNullException.ThrowIfNull(r3);
        return r1.IsSuccess && r2.IsSuccess && r3.IsSuccess
            ? Result<(T1, T2, T3)>.Success((r1.Value, r2.Value, r3.Value))
            : Result<(T1, T2, T3)>.Failure(CollectErrors(r1, r2, r3));
    }

    /// <summary>
    /// Combines four results: success with a tuple of all values when all succeed,
    /// otherwise a failure aggregating ALL errors.
    /// </summary>
    public static Result<(T1, T2, T3, T4)> Combine<T1, T2, T3, T4>(
        Result<T1> r1, Result<T2> r2, Result<T3> r3, Result<T4> r4)
    {
        ArgumentNullException.ThrowIfNull(r1);
        ArgumentNullException.ThrowIfNull(r2);
        ArgumentNullException.ThrowIfNull(r3);
        ArgumentNullException.ThrowIfNull(r4);
        return r1.IsSuccess && r2.IsSuccess && r3.IsSuccess && r4.IsSuccess
            ? Result<(T1, T2, T3, T4)>.Success((r1.Value, r2.Value, r3.Value, r4.Value))
            : Result<(T1, T2, T3, T4)>.Failure(CollectErrors(r1, r2, r3, r4));
    }

    /// <summary>
    /// Combines any number of results into one without a value: success when all succeed,
    /// otherwise a failure aggregating ALL errors in argument order.
    /// </summary>
    public static Result Combine(params IResultBase[] results)
    {
        ArgumentNullException.ThrowIfNull(results);
        if (Array.IndexOf(results, null) >= 0)
            throw new ArgumentNullException(nameof(results), "Result collection must not contain null.");
        var errors = CollectErrors(results);
        return errors.Count == 0 ? Ok : Failure(errors);
    }

    private static List<Error> CollectErrors(params IResultBase[] results)
    {
        var errors = new List<Error>();
        foreach (var result in results)
            errors.AddRange(result.Errors);
        return errors;
    }
}
