using AwesomeAssertions;
using AwesomeAssertions.Execution;
using AwesomeAssertions.Primitives;
using Koto.Application;
using Koto.Domain;

namespace Koto.Testing.Assertions;

/// <summary>
/// Extension method entry points for result assertions: <see cref="Result{T}"/> and <see cref="Result"/>
/// (domain), <see cref="AppResult{T}"/> and <see cref="AppResult"/> (handlers).
/// </summary>
public static class ResultAssertionsExtensions
{
    /// <summary>Returns an assertions object for a domain <paramref name="result"/>.</summary>
    public static ResultAssertions<T> Should<T>(this Result<T> result) =>
        new(result, AssertionChain.GetOrCreate());

    /// <summary>Returns an assertions object for a domain <paramref name="result"/> without a value.</summary>
    public static ResultAssertions Should(this Result result) =>
        new(result, AssertionChain.GetOrCreate());

    /// <summary>Returns an assertions object for an application <paramref name="result"/>.</summary>
    public static AppResultAssertions<T> Should<T>(this AppResult<T> result) =>
        new(result, AssertionChain.GetOrCreate());

    /// <summary>Returns an assertions object for an application <paramref name="result"/> without a value.</summary>
    public static AppResultAssertions Should(this AppResult result) =>
        new(result, AssertionChain.GetOrCreate());
}

/// <summary>Assertions shared by every result type: success, failure and the error codes it carries.</summary>
/// <typeparam name="TSubject">The result type under test.</typeparam>
/// <typeparam name="TAssertions">The concrete assertions type, returned for chaining.</typeparam>
public abstract class ResultAssertionsBase<TSubject, TAssertions> : ReferenceTypeAssertions<TSubject, TAssertions>
    where TSubject : class, IResultBase
    where TAssertions : ResultAssertionsBase<TSubject, TAssertions>
{
    /// <summary>Initializes the assertions for <paramref name="subject"/>.</summary>
    protected ResultAssertionsBase(TSubject subject, AssertionChain assertionChain)
        : base(subject, assertionChain) { }

    /// <inheritdoc/>
    protected override string Identifier => "result";

    /// <summary>How a success is described in a failure message, e.g. <c>"it succeeded with value 42"</c>.</summary>
    private protected virtual string DescribeSuccess() => "it succeeded";

    private protected TAssertions Self => (TAssertions)this;

    private string FirstErrorCode => Subject.IsFailure ? Subject.Errors[0].Code : "(none)";

    /// <summary>Asserts success; shared by every result type, each of which returns what fits it.</summary>
    private protected void BeSuccessCore(string because, object[] becauseArgs) =>
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsSuccess)
            .FailWith("Expected result to be a success{reason}, but it failed with error {0}.", FirstErrorCode);

    /// <summary>Asserts that the result is a failure.</summary>
    public AndConstraint<TAssertions> BeFailure(string because = "", params object[] becauseArgs)
    {
        // The description reads the value, which only a successful result has.
        var outcome = Subject.IsSuccess ? Escape(DescribeSuccess()) : "it failed";
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsFailure)
            .FailWith("Expected result to be a failure{reason}, but " + outcome + ".");
        return new AndConstraint<TAssertions>(Self);
    }

    /// <summary>Asserts that the result is a failure whose first error has <paramref name="errorCode"/>.</summary>
    public AndConstraint<TAssertions> BeFailureWith(string errorCode, string because = "", params object[] becauseArgs)
    {
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsFailure)
            .FailWith("Expected result to be a failure with code {0}{reason}, but it succeeded.", errorCode)
            .Then
            .ForCondition(FirstErrorCode == errorCode)
            .FailWith("Expected result error code to be {0}{reason}, but found {1}.", errorCode, FirstErrorCode);
        return new AndConstraint<TAssertions>(Self);
    }

    /// <summary>Asserts that the result is a failure carrying exactly the specified error codes, in order.</summary>
    public AndConstraint<TAssertions> HaveErrors(params string[] errorCodes)
    {
        var actual = Subject.Errors.Select(e => e.Code).ToArray();
        CurrentAssertionChain
            .ForCondition(Subject.IsFailure)
            .FailWith("Expected result to be a failure with codes {0}, but it succeeded.", errorCodes)
            .Then
            .ForCondition(actual.SequenceEqual(errorCodes))
            .FailWith("Expected result error codes to be {0}, but found {1}.", errorCodes, actual);
        return new AndConstraint<TAssertions>(Self);
    }

    /// <summary>
    /// Asserts that the result is a failure whose first error is the rule <typeparamref name="TError"/>;
    /// <c>Which</c> is that error, so its data can be asserted:
    /// <c>result.Should().BeFailureWith&lt;InsufficientFunds&gt;().Which.Available.Should().Be(10);</c>
    /// On an application result the domain error is looked up inside the <see cref="EnrichedError"/> that carries it.
    /// </summary>
    public AndWhichConstraint<TAssertions, TError> BeFailureWith<TError>(string because = "", params object[] becauseArgs)
        where TError : Error
    {
        var first = Subject.IsFailure ? Subject.Errors[0] : null;
        var match = first is null ? null : Find<TError>(first);
        var name = typeof(TError).Name;
        // The rule may be there behind another one: say so, and name the assertion that looks past the first error.
        var elsewhere = Subject.IsFailure && Subject.Errors.Skip(1).Any(error => Find<TError>(error) is not null)
            ? $" {name} is among the other errors: to find it anywhere, use HaveError<{name}>()."
            : "";
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsFailure)
            .FailWith("Expected result to be a failure with " + name + "{reason}, but it succeeded.")
            .Then
            .ForCondition(match is not null)
            .FailWith("Expected result to be a failure with " + name + "{reason}, but its first error is " +
                      Escape(Describe(first)) + "." + Escape(elsewhere));
        return new AndWhichConstraint<TAssertions, TError>(Self, match!);
    }

    /// <summary>
    /// Asserts that the result is a failure carrying the rule <typeparamref name="TError"/> anywhere among
    /// its errors; <c>Which</c> is the first such error.
    /// </summary>
    public AndWhichConstraint<TAssertions, TError> HaveError<TError>(string because = "", params object[] becauseArgs)
        where TError : Error
    {
        var match = Subject.Errors.Select(Find<TError>).FirstOrDefault(found => found is not null);
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsFailure)
            .FailWith("Expected result to have the error " + typeof(TError).Name + "{reason}, but it succeeded.")
            .Then
            .ForCondition(match is not null)
            .FailWith("Expected result to have the error " + typeof(TError).Name + "{reason}, but found " +
                      Escape(string.Join(", ", Subject.Errors.Select(Describe))) + ".");
        return new AndWhichConstraint<TAssertions, TError>(Self, match!);
    }

    // A handler's error is an EnrichedError around the domain error: look through the wrapper.
    private static TError? Find<TError>(Error error)
        where TError : Error =>
        error as TError ?? (error is EnrichedError enriched ? Find<TError>(enriched.Inner) : null);

    private static string Describe(Error? error)
    {
        if (error is null)
            return "(none)";
        var rule = error is EnrichedError enriched && error.GetType() == typeof(EnrichedError) ? enriched.Inner : error;
        return $"{rule.GetType().Name} ({error.Code})";
    }

    /// <summary>Asserts success with <paramref name="expected"/> as the value; shared by the results that carry one.</summary>
    private protected AndConstraint<TAssertions> HaveValueCore<T>(T? actual, T expected, string because, object[] becauseArgs)
    {
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsSuccess)
            .FailWith("Expected result to have value {0}{reason}, but it failed with error {1}.", expected, FirstErrorCode)
            .Then
            .ForCondition(Equals(actual, expected))
            .FailWith("Expected result value to be {0}{reason}, but found {1}.", expected, actual);
        return new AndConstraint<TAssertions>(Self);
    }

    /// <summary>Asserts a failure with at least one error bound to <paramref name="field"/>; shared by the application results.</summary>
    private protected AndConstraint<TAssertions> HaveErrorForFieldCore(
        IEnumerable<EnrichedError> errors, string field, string because, object[] becauseArgs)
    {
        var fields = errors.Select(e => e.Field).ToArray();
        CurrentAssertionChain
            .BecauseOf(because, becauseArgs)
            .ForCondition(Subject.IsFailure)
            .FailWith("Expected result to have an error for field {0}{reason}, but it succeeded.", field)
            .Then
            .ForCondition(fields.Any(f => string.Equals(f, field, StringComparison.OrdinalIgnoreCase)))
            .FailWith("Expected result to have an error for field {0}{reason}, but found fields {1}.",
                field, fields.Select(f => f ?? "(none)").ToArray());
        return new AndConstraint<TAssertions>(Self);
    }

    // FailWith treats braces as placeholders; a value rendered into the message text must not be read as one.
    private static string Escape(string text) => text.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal);
}

/// <summary>AwesomeAssertions assertions for <see cref="Result{T}"/>.</summary>
/// <typeparam name="T">The result value type.</typeparam>
public sealed class ResultAssertions<T> : ResultAssertionsBase<Result<T>, ResultAssertions<T>>
{
    /// <inheritdoc/>
    public ResultAssertions(Result<T> subject, AssertionChain assertionChain)
        : base(subject, assertionChain) { }

    private protected override string DescribeSuccess() => Subject.IsSuccess ? $"it succeeded with value {Subject.Value}" : "it succeeded";

    /// <summary>
    /// Asserts that the result is a success; <c>Which</c> is its value:
    /// <c>Order.Place(…).Should().BeSuccess().Which.Lines.Should().HaveCount(2);</c>
    /// </summary>
    public AndWhichConstraint<ResultAssertions<T>, T> BeSuccess(string because = "", params object[] becauseArgs)
    {
        BeSuccessCore(because, becauseArgs);
        return new AndWhichConstraint<ResultAssertions<T>, T>(Self, Subject.IsSuccess ? Subject.Value : default!);
    }

    /// <summary>Asserts that the result is a success with the specified value.</summary>
    public AndConstraint<ResultAssertions<T>> HaveValue(T expected, string because = "", params object[] becauseArgs) =>
        HaveValueCore(Subject.IsSuccess ? Subject.Value : default, expected, because, becauseArgs);
}

/// <summary>AwesomeAssertions assertions for <see cref="Result"/> — a domain result without a value.</summary>
public sealed class ResultAssertions : ResultAssertionsBase<Result, ResultAssertions>
{
    /// <inheritdoc/>
    public ResultAssertions(Result subject, AssertionChain assertionChain)
        : base(subject, assertionChain) { }

    /// <summary>Asserts that the result is a success.</summary>
    public AndConstraint<ResultAssertions> BeSuccess(string because = "", params object[] becauseArgs)
    {
        BeSuccessCore(because, becauseArgs);
        return new AndConstraint<ResultAssertions>(Self);
    }
}

/// <summary>AwesomeAssertions assertions for <see cref="AppResult{T}"/>.</summary>
/// <typeparam name="T">The result value type.</typeparam>
public sealed class AppResultAssertions<T> : ResultAssertionsBase<AppResult<T>, AppResultAssertions<T>>
{
    /// <inheritdoc/>
    public AppResultAssertions(AppResult<T> subject, AssertionChain assertionChain)
        : base(subject, assertionChain) { }

    private protected override string DescribeSuccess() => Subject.IsSuccess ? $"it succeeded with value {Subject.Value}" : "it succeeded";

    /// <summary>Asserts that the result is a success; <c>Which</c> is its value.</summary>
    public AndWhichConstraint<AppResultAssertions<T>, T> BeSuccess(string because = "", params object[] becauseArgs)
    {
        BeSuccessCore(because, becauseArgs);
        return new AndWhichConstraint<AppResultAssertions<T>, T>(Self, Subject.IsSuccess ? Subject.Value : default!);
    }

    /// <summary>Asserts that the result is a success with the specified value.</summary>
    public AndConstraint<AppResultAssertions<T>> HaveValue(T expected, string because = "", params object[] becauseArgs) =>
        HaveValueCore(Subject.IsSuccess ? Subject.Value : default, expected, because, becauseArgs);

    /// <summary>
    /// Asserts that the result is a failure with at least one error bound to <paramref name="field"/>.
    /// The comparison ignores case, so the wire name (<c>"email"</c>) and <c>nameof(cmd.Email)</c> both match.
    /// </summary>
    public AndConstraint<AppResultAssertions<T>> HaveErrorForField(string field, string because = "", params object[] becauseArgs) =>
        HaveErrorForFieldCore(Subject.Errors, field, because, becauseArgs);
}

/// <summary>AwesomeAssertions assertions for <see cref="AppResult"/> — an application result without a value.</summary>
public sealed class AppResultAssertions : ResultAssertionsBase<AppResult, AppResultAssertions>
{
    /// <inheritdoc/>
    public AppResultAssertions(AppResult subject, AssertionChain assertionChain)
        : base(subject, assertionChain) { }

    /// <summary>Asserts that the result is a success.</summary>
    public AndConstraint<AppResultAssertions> BeSuccess(string because = "", params object[] becauseArgs)
    {
        BeSuccessCore(because, becauseArgs);
        return new AndConstraint<AppResultAssertions>(Self);
    }

    /// <summary>
    /// Asserts that the result is a failure with at least one error bound to <paramref name="field"/>.
    /// The comparison ignores case, so the wire name (<c>"email"</c>) and <c>nameof(cmd.Email)</c> both match.
    /// </summary>
    public AndConstraint<AppResultAssertions> HaveErrorForField(string field, string because = "", params object[] becauseArgs) =>
        HaveErrorForFieldCore(Subject.Errors, field, because, becauseArgs);
}
