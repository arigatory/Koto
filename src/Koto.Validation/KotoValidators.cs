using System.Reflection;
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
    /// value that is not there. Whether a value is needed is said by the request itself, in the type of the
    /// property:
    /// <list type="bullet">
    /// <item><description><c>string Email</c> — required: a missing value is reported as <see cref="Errors.General.ValueIsRequired"/>;</description></item>
    /// <item><description><c>string? Phone</c>, <c>int? Copies</c> — optional: it may be absent, and when it is there it must be valid.</description></item>
    /// </list>
    /// The line in the validator is the same for both. A request compiled without nullable annotations says
    /// nothing about absence, so its values are required.
    /// </para>
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, TSource?> MustBeValueObject<T, TSource, TValueObject>(
        this IRuleBuilder<T, TSource?> ruleBuilder,
        Func<TSource, Result<TValueObject>> factory)
        where TSource : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        var mayBeAbsent = MayBeAbsent(ruleBuilder);
        return ruleBuilder.Custom((value, ctx) =>
        {
            if (value is null)
            {
                if (!mayBeAbsent)
                    ctx.AddFailure(CreateFailure(ctx.PropertyPath, new Errors.General.ValueIsRequired()));
                return;
            }

            Report(factory(value), ctx);
        });
    }

    /// <summary>
    /// The same rule for an optional value type (<c>int? Copies</c>, <c>Guid? ParentId</c>): the property may
    /// be absent, and when it is there the factory decides.
    /// </summary>
    public static IRuleBuilderOptionsConditions<T, TSource?> MustBeValueObject<T, TSource, TValueObject>(
        this IRuleBuilder<T, TSource?> ruleBuilder,
        Func<TSource, Result<TValueObject>> factory)
        where TSource : struct
    {
        ArgumentNullException.ThrowIfNull(factory);
        return ruleBuilder.Custom((value, ctx) =>
        {
            if (value is { } present) Report(factory(present), ctx);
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
        foreach (var error in parsed.Errors)
            ctx.AddFailure(CreateFailure(ctx.PropertyPath, error));
    }

    // Did the request declare the property as one that may be absent (string?, a list of string?)?
    private static bool MayBeAbsent<T, TProperty>(IRuleBuilder<T, TProperty> ruleBuilder)
    {
        // FluentValidation hands out the rule behind a builder through Configure.
        IValidationRule<T, TProperty>? rule = null;
        if (ruleBuilder is IRuleBuilderOptions<T, TProperty> options) options.Configure(configured => rule = configured);
        else if (ruleBuilder is IRuleBuilderInitial<T, TProperty> initial) initial.Configure(configured => rule = configured);

        var declared = rule?.Member switch
        {
            PropertyInfo property => new NullabilityInfoContext().Create(property),
            FieldInfo field => new NullabilityInfoContext().Create(field),
            _ => null,
        };

        // RuleForEach: the rule is about the elements of the collection the member holds.
        if (rule is ICollectionRule<T, TProperty>)
            declared = declared?.ElementType ?? declared?.GenericTypeArguments.FirstOrDefault();

        return declared?.ReadState == NullabilityState.Nullable;
    }

    private static ValidationFailure CreateFailure(string propertyPath, Error error) =>
        new(propertyPath, error.Message)
        {
            ErrorCode = error.Code,
            CustomState = error,
        };
}
