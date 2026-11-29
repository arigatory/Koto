using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// Outcome of an application use case that returns no value (a void command): either <see cref="Ok"/> or
/// one or more <see cref="EnrichedError"/>s. A domain outcome flows in as it is — an <see cref="Error"/>,
/// an <see cref="ErrorList{TError}"/> or a whole <see cref="Result"/> converts implicitly:
/// <code>
/// public async Task&lt;AppResult&gt; HandleAsync(CancelOrderCommand command, CancellationToken ct)
/// {
///     var order = await orders.GetByIdAsync(command.OrderId, ct);
///     if (order is null) return new OrderNotFound(command.OrderId);
///
///     return order.Cancel(command.Reason);
/// }
/// </code>
/// Use <c>ForField</c> / <c>Enrich(map)</c> when the handler has something to add to an error.
/// </summary>
public sealed class AppResult : IResultBase, IAppResultFactory<AppResult>
{
    private readonly ErrorList<EnrichedError> _errors;

    private AppResult(ErrorList<EnrichedError> errors) => _errors = errors;

    /// <summary>The successful result.</summary>
    public static AppResult Ok { get; } = new(default);

    /// <summary><c>true</c> when the use case succeeded.</summary>
    public bool IsSuccess => _errors.Count == 0;

    /// <summary><c>true</c> when the use case failed.</summary>
    public bool IsFailure => !IsSuccess;

    /// <summary>The first error — the headline of the failure. Throws <see cref="InvalidOperationException"/> on success.</summary>
    public EnrichedError FirstError => IsFailure
        ? _errors[0]
        : throw new InvalidOperationException("Cannot access FirstError on a successful result.");

    /// <summary>All errors of a failed result; empty on success.</summary>
    public ErrorList<EnrichedError> Errors => _errors;

    IReadOnlyList<Error> IResultBase.Errors => _errors;

    /// <summary>The successful result; the same instance as <see cref="Ok"/>.</summary>
    public static AppResult Success() => Ok;

    /// <summary>Creates a failed result wrapping <paramref name="error"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <c>null</c>.</exception>
    public static AppResult Failure(EnrichedError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new((ErrorList<EnrichedError>)error);
    }

    /// <summary>Creates a failed result carrying all of <paramref name="errors"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="errors"/> (or an element) is <c>null</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static AppResult Failure(IEnumerable<EnrichedError> errors) =>
        Failure(new ErrorList<EnrichedError>(errors));

    /// <summary>Creates a failed result carrying all of <paramref name="errors"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static AppResult Failure(ErrorList<EnrichedError> errors)
    {
        if (errors.Count == 0)
            throw new ArgumentException(
                "A failed result requires at least one error. Did you return the Errors of a successful result?",
                nameof(errors));
        return new(errors);
    }

    static AppResult IAppResultFactory<AppResult>.FromErrors(IReadOnlyList<EnrichedError> errors) =>
        Failure(errors);

    /// <summary>Implicitly wraps an enriched error in a failed result.</summary>
    public static implicit operator AppResult(EnrichedError error) => Failure(error);

    /// <summary>Implicitly wraps a non-empty enriched error list in a failed result.</summary>
    public static implicit operator AppResult(ErrorList<EnrichedError> errors) => Failure(errors);

    /// <summary>Implicitly wraps a domain error in a failed result, without additions (<c>return new OrderNotFound(id);</c>).</summary>
    public static implicit operator AppResult(Error error) => Failure(error.Enrich());

    /// <summary>Implicitly wraps a non-empty domain error list in a failed result, without additions (<c>return order.Errors;</c>).</summary>
    public static implicit operator AppResult(ErrorList<Error> errors) => Failure(errors.Enrich());

    /// <summary>Implicitly converts a domain outcome: success stays success, every error is kept (<c>return order.Cancel(reason);</c>).</summary>
    public static implicit operator AppResult(Result result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsSuccess ? Ok : Failure(result.Errors.Enrich());
    }

    /// <summary>Projects the result to a single value by providing handlers for both cases.</summary>
    public TResult Match<TResult>(Func<TResult> onSuccess, Func<ErrorList<EnrichedError>, TResult> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);
        return IsSuccess ? onSuccess() : onFailure(_errors);
    }

    /// <summary>Async version of <see cref="Match{TResult}"/> where both handlers are asynchronous.</summary>
    public Task<TResult> MatchAsync<TResult>(
        Func<Task<TResult>> onSuccess, Func<ErrorList<EnrichedError>, Task<TResult>> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);
        return IsSuccess ? onSuccess() : onFailure(_errors);
    }

    /// <summary>Async version of <see cref="Match{TResult}"/> where only the success handler is asynchronous.</summary>
    public Task<TResult> MatchAsync<TResult>(
        Func<Task<TResult>> onSuccess, Func<ErrorList<EnrichedError>, TResult> onFailure)
    {
        ArgumentNullException.ThrowIfNull(onSuccess);
        ArgumentNullException.ThrowIfNull(onFailure);
        return IsSuccess ? onSuccess() : Task.FromResult(onFailure(_errors));
    }
}
