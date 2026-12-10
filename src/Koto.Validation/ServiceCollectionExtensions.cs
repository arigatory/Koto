using System.Reflection;
using FluentValidation;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Koto.Validation;

/// <summary>DI registration helpers for <c>Koto.Validation</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers every <see cref="IValidator{T}"/> found in <paramref name="assemblies"/>. Nothing else: where
    /// validation runs is said once, in <c>AddKotoApplication(o =&gt; o.AddLoggingBehavior().AddValidationBehavior()…)</c>.
    /// A validator without constructor parameters keeps no state and is a singleton; one that takes services
    /// (a DbContext for a uniqueness rule) is scoped.
    /// <para>
    /// Before the first command the application checks that every validator will run: the validation behavior is
    /// in the pipeline, and each validator validates a command, a query or a part of one — a validator written
    /// for an HTTP request DTO is refused instead of being silently ignored.
    /// </para>
    /// </summary>
    public static IServiceCollection AddKotoValidation(
        this IServiceCollection services,
        params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        var registry = services.FirstOrDefault(d => d.ServiceType == typeof(ValidatorRegistry))?.ImplementationInstance as ValidatorRegistry;
        if (registry is null)
        {
            registry = new ValidatorRegistry();
            services.AddSingleton(registry);
        }

        foreach (var assembly in assemblies)
        {
            foreach (var type in AssemblyScanning.GetLoadableTypes(assembly)
                         .Where(t => !t.IsAbstract && !t.IsInterface && !t.IsGenericTypeDefinition))
            {
                var lifetime = type.GetConstructors().All(c => c.GetParameters().Length == 0)
                    ? ServiceLifetime.Singleton
                    : ServiceLifetime.Scoped;
                foreach (var iface in type.GetInterfaces().Where(IsValidatorInterface))
                {
                    var descriptor = ServiceDescriptor.Describe(iface, type, lifetime);
                    if (services.Any(d => d.ServiceType == iface && d.ImplementationType == type))
                        continue;
                    services.Add(descriptor);
                    registry.Add(type, iface.GetGenericArguments()[0]);
                }
            }
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IKotoStartupCheck, ValidatorWiringCheck>());
        return services;
    }

    private static bool IsValidatorInterface(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IValidator<>);
}

/// <summary>The validators <c>AddKotoValidation</c> registered, for the start-up check.</summary>
internal sealed class ValidatorRegistry
{
    private readonly List<(Type Validator, Type Validated)> _entries = [];

    public IReadOnlyList<(Type Validator, Type Validated)> Entries => _entries;

    public void Add(Type validator, Type validated) => _entries.Add((validator, validated));
}

/// <summary>
/// Every registered validator will run: the behavior is in the pipeline, inside the log and before the transaction
/// opens, and the validator validates a request.
/// </summary>
internal sealed class ValidatorWiringCheck(ValidatorRegistry registry) : IKotoStartupCheck
{
    private const string Order = "o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior()";

    public IEnumerable<string> FindProblems(KotoStartupContext context)
    {
        var behaviors = context.Behaviors.ToList();
        var validation = behaviors.IndexOf(typeof(ValidationBehavior<,>));
        var transaction = behaviors.IndexOf(typeof(TransactionBehavior<,>));
        var logging = behaviors.IndexOf(typeof(LoggingBehavior<,>));
        if (validation >= 0 && transaction >= 0 && validation > transaction)
        {
            yield return
                "ValidationBehavior runs inside TransactionBehavior: every invalid command opens and rolls back a " +
                "transaction, and is repeated with the command after a conflict. Behaviors run in the order they are added, " +
                $"across every AddKotoApplication call; add them in one call: {Order}.";
        }

        if (validation >= 0 && logging > validation)
        {
            yield return
                "LoggingBehavior runs inside ValidationBehavior: a command refused by a validator is never logged. " +
                $"Behaviors run in the order they are added, across every AddKotoApplication call; add them in one call: {Order}.";
        }

        if (registry.Entries.Count == 0)
            yield break;

        if (!context.Behaviors.Contains(typeof(ValidationBehavior<,>)))
        {
            var names = string.Join(", ", registry.Entries.Select(e => e.Validator.Name).Distinct().Take(5));
            yield return
                $"AddKotoValidation registered validators ({names}{(registry.Entries.Count > 5 ? ", …" : "")}), but they would never run: " +
                "the validation behavior is not in the pipeline. Put it where it belongs: " +
                "AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), …).";
        }

        var parts = PartsOf(context.RequestTypes);
        foreach (var (validator, validated) in registry.Entries)
        {
            if (RequestTypes(validated) || parts.Contains(validated) || IsFastEndpointsValidator(validator))
                continue;
            yield return
                $"{validator.FullName} validates {validated.FullName}, which is not a command or a query, nor a part of one: " +
                "ValidationBehavior runs the validators of the dispatched command or query only, so this one would never run. " +
                "Validate the command instead (AbstractValidator<YourCommand>), or remove the validator.";
        }
    }

    private static bool RequestTypes(Type type) =>
        typeof(ICommandBase).IsAssignableFrom(type) || typeof(IQueryBase).IsAssignableFrom(type);

    // FastEndpoints runs its own Validator<TRequest> on the request DTO; that is not ours to judge.
    private static bool IsFastEndpointsValidator(Type validator)
    {
        for (var type = validator.BaseType; type is not null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition().FullName == "FastEndpoints.Validator`1")
                return true;
        }

        return false;
    }

    // Types a command or query is made of (properties, list elements), recursively: a child validator
    // (RuleForEach(x => x.Lines).SetValidator(new LineValidator())) validates one of them.
    private static HashSet<Type> PartsOf(IEnumerable<Type> requests)
    {
        var parts = new HashSet<Type>();
        var pending = new Stack<Type>(requests);
        while (pending.Count > 0)
        {
            var type = pending.Pop();
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (var part in Unwrap(property.PropertyType))
                {
                    if (part.Assembly == typeof(object).Assembly || !parts.Add(part))
                        continue;
                    pending.Push(part);
                }
            }
        }

        return parts;
    }

    private static IEnumerable<Type> Unwrap(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return [underlying];
        if (type.IsArray)
            return Unwrap(type.GetElementType()!);
        if (type.IsGenericType)
            return type.GetGenericArguments().SelectMany(Unwrap).Prepend(type);
        return [type];
    }
}
