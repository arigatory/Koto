using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Answers whether the container can build a type, without building anything: it reads constructors the way the
/// built-in container chooses them and follows registered implementations down. A constructor that needs the
/// request (<c>IHttpContextAccessor.HttpContext!.User</c>) is never called, so checking it outside a request is safe.
/// </summary>
internal sealed class ServiceGraph(IServiceProviderIsService registered, IServiceCollection? descriptors)
{
    private readonly Dictionary<Type, string?> _known = [];

    /// <summary>The first thing missing on the way to building <paramref name="implementation"/>, or <c>null</c>.</summary>
    public string? MissingFor(Type implementation) => Check(implementation, depth: 0);

    private string? Check(Type implementation, int depth)
    {
        if (_known.TryGetValue(implementation, out var known))
            return known;
        // A cycle or a very deep graph is the container's business to report; stop following it here.
        if (depth > 32)
            return null;
        _known[implementation] = null;

        var constructors = implementation.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .ToArray();
        if (constructors.Length == 0)
            return _known[implementation] = null;

        // The container takes the longest constructor whose parameters it can all supply.
        var chosen = constructors.FirstOrDefault(c => c.GetParameters().All(Suppliable));
        if (chosen is null)
        {
            var missing = constructors[0].GetParameters().First(p => !Suppliable(p)).ParameterType;
            return _known[implementation] = $"{Name(implementation)} needs {Name(missing)}, which is not registered";
        }

        foreach (var parameter in chosen.GetParameters())
        {
            if (!registered.IsService(parameter.ParameterType))
                continue;
            foreach (var dependency in Implementations(parameter.ParameterType))
            {
                if (Check(dependency, depth + 1) is { } deeper)
                    return _known[implementation] = $"{Name(implementation)} → {deeper}";
            }
        }

        return null;
    }

    private bool Suppliable(ParameterInfo parameter) =>
        parameter.HasDefaultValue
        || parameter.GetCustomAttribute<FromKeyedServicesAttribute>() is not null
        || registered.IsService(parameter.ParameterType);

    /// <summary>The implementation types the container would build for <paramref name="service"/>, when it builds them by constructor.</summary>
    public IEnumerable<Type> Implementations(Type service)
    {
        if (descriptors is null)
            yield break;

        if (service.IsGenericType && service.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            var element = service.GetGenericArguments()[0];
            foreach (var descriptor in Matching(element))
            {
                if (Implementation(descriptor, element) is { } each)
                    yield return each;
            }

            yield break;
        }

        if (Matching(service).LastOrDefault() is { } last && Implementation(last, service) is { } single)
            yield return single;
    }

    private IEnumerable<ServiceDescriptor> Matching(Type service)
    {
        var definition = service.IsConstructedGenericType ? service.GetGenericTypeDefinition() : null;
        // A closed registration wins over the open generic one, as in the container.
        var closed = descriptors!.Where(d => !d.IsKeyedService && d.ServiceType == service).ToArray();
        return closed.Length > 0 || definition is null
            ? closed
            : descriptors!.Where(d => !d.IsKeyedService && d.ServiceType == definition);
    }

    private static Type? Implementation(ServiceDescriptor descriptor, Type service)
    {
        if (descriptor.ImplementationType is not { } type)
            return null;   // an instance or a factory: nothing to read
        if (!type.IsGenericTypeDefinition)
            return type;
        try
        {
            return type.MakeGenericType(service.GetGenericArguments());
        }
        catch (ArgumentException)
        {
            return null;   // constraints do not fit: the container skips it too
        }
    }

    internal static string Name(Type type)
    {
        if (!type.IsGenericType)
            return type.FullName ?? type.Name;
        var name = type.GetGenericTypeDefinition().FullName ?? type.Name;
        name = name[..name.IndexOf('`', StringComparison.Ordinal)];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>";
    }
}
