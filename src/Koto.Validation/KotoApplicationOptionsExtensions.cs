using Koto.Application;

namespace Koto.Validation;

/// <summary>Puts the validation pipeline behavior into the behavior chain.</summary>
public static class KotoApplicationOptionsExtensions
{
    /// <summary>
    /// Adds <see cref="ValidationBehavior{TRequest,TResponse}"/> at this position — the only way to put it in the
    /// pipeline: <c>o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior()</c> validates inside
    /// the log and before the transaction opens. <c>AddKotoValidation(assemblies)</c> registers the validators.
    /// </summary>
    public static KotoApplicationOptions AddValidationBehavior(this KotoApplicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AddBehavior(typeof(ValidationBehavior<,>));
    }
}
