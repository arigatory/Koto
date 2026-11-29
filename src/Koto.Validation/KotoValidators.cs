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
    /// A factory parses: it answers whether what it was given is a valid value. Whether a value is needed at
    /// all is the request's rule, not the value object's, so a missing value (<c>null</c>) never reaches the
    /// factory — it is reported as <see cref="Errors.General.ValueIsRequired"/>. For a property that may be
    /// absent: <c>RuleFor(x =&gt; x.Phone!).MustBeValueObject(Phone.Create).When(x =&gt; x.Phone is not null)</c>.
    /// </para>
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, TSource> MustBeValueObject<T, TSource, TValueObject>(
        this IRuleBuilder<T, TSource> ruleBuilder,
        Func<TSource, Result<TValueObject>> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return ruleBuilder.Custom((value, ctx) =>
        {
            if (value is null)
            {
                ctx.AddFailure(CreateFailure(ctx.PropertyPath, new Errors.General.ValueIsRequired()));
                return;
            }

            var result = factory(value);
            if (result.IsSuccess) return;
            foreach (var error in result.Errors)
                ctx.AddFailure(CreateFailure(ctx.PropertyPath, error));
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

    private static ValidationFailure CreateFailure(string propertyPath, Error error) =>
        new(propertyPath, error.Message)
        {
            ErrorCode = error.Code,
            CustomState = error,
        };
}
