using FluentValidation;
using FluentValidation.Results;
using Koto.Domain;

namespace Koto.Validation;

/// <summary>
/// FluentValidation extension methods that delegate to domain factory methods, keeping validation
/// logic in one place (the domain model). Each domain <see cref="Error"/> travels as structured state
/// (<see cref="ValidationFailure.CustomState"/> + <see cref="ValidationFailure.ErrorCode"/>) so the
/// pipeline can surface real error codes per field.
/// </summary>
public static class KotoValidators
{
    /// <summary>
    /// Validates a property by invoking a domain factory
    /// (e.g. <c>RuleFor(x =&gt; x.Email).MustBeValueObject(Email.Create)</c>).
    /// The validation logic stays in the domain; the validator only calls it.
    /// Works for any source type: <see cref="string"/>, <see cref="int"/>, <see cref="Guid"/>, …
    /// <para>
    /// A factory parses: it answers whether what it was given is a valid value, and is never asked about a
    /// value that is not there. A missing value (<c>null</c>) is reported as
    /// <see cref="Errors.General.ValueIsRequired"/> — whether a value is needed is the request's rule, not the
    /// value object's. That a value may be absent is said by the validator, in the open:
    /// <c>RuleFor(x =&gt; x.Phone).MustBeValueObject(Phone.Create).When(x =&gt; x.Phone is not null)</c>.
    /// </para>
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, TSource?> MustBeValueObject<T, TSource, TValueObject>(
        this IRuleBuilder<T, TSource?> ruleBuilder,
        Func<TSource, Result<TValueObject>> factory)
        where TSource : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        return ruleBuilder.Custom((value, ctx) =>
        {
            if (value is null) Report(new Errors.General.ValueIsRequired(), ctx);
            else Report(factory(value), ctx);
        });
    }

    /// <summary>The same rule for a nullable value type (<c>int? Copies</c>, <c>Guid? ParentId</c>).</summary>
    public static IRuleBuilderOptionsConditions<T, TSource?> MustBeValueObject<T, TSource, TValueObject>(
        this IRuleBuilder<T, TSource?> ruleBuilder,
        Func<TSource, Result<TValueObject>> factory)
        where TSource : struct
    {
        ArgumentNullException.ThrowIfNull(factory);
        return ruleBuilder.Custom((value, ctx) =>
        {
            if (value is { } present) Report(factory(present), ctx);
            else Report(new Errors.General.ValueIsRequired(), ctx);
        });
    }

    /// <summary>
    /// Validates that a collection contains between <paramref name="min"/> and <paramref name="max"/> items,
    /// failing with <see cref="Errors.General.CollectionIsTooSmall"/> / <see cref="Errors.General.CollectionIsTooLarge"/>.
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, IEnumerable<TElement>> ListMustContainNumberOfItems<T, TElement>(
        this IRuleBuilder<T, IEnumerable<TElement>> ruleBuilder,
        int? min = null,
        int? max = null)
    {
        return ruleBuilder.Custom((value, ctx) =>
        {
            var list = value as IList<TElement> ?? value.ToList();
            if (min.HasValue && list.Count < min.Value)
                ctx.AddFailure(CreateFailure(ctx.PropertyPath, new Errors.General.CollectionIsTooSmall(min.Value, list.Count)));
            else if (max.HasValue && list.Count > max.Value)
                ctx.AddFailure(CreateFailure(ctx.PropertyPath, new Errors.General.CollectionIsTooLarge(max.Value, list.Count)));
        });
    }

    private static void Report<T, TValueObject>(Result<TValueObject> parsed, ValidationContext<T> ctx)
    {
        foreach (var error in parsed.Errors) Report(error, ctx);
    }

    private static void Report<T>(Error error, ValidationContext<T> ctx) =>
        ctx.AddFailure(CreateFailure(ctx.PropertyPath, error));

    private static ValidationFailure CreateFailure(string propertyPath, Error error) =>
        new(propertyPath, error.Message)
        {
            ErrorCode = error.Code,
            CustomState = error,
        };
}
