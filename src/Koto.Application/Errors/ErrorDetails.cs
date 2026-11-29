using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// Flattens an error into its wire <c>details</c>: the public properties of every record in the chain
/// (camelCase keys) plus <see cref="EnrichedError.Details"/>. The members declared by <see cref="Error"/>
/// and <see cref="EnrichedError"/> themselves (<c>Code</c>, <c>Message</c>, <c>Inner</c>, <c>Field</c>,
/// <c>Details</c>) are not details; a property with one of those names declared on your own record is.
/// Properties holding an <see cref="Error"/> are flattened recursively (each error visited once).
/// A <see cref="StronglyTypedId{T}"/> goes to the wire as its underlying value, so an error can name an
/// entity by its typed id (<c>OrderAlreadyCancelled(OrderId OrderId)</c>) and the client still reads
/// <c>"orderId": "7c9e…"</c>. Outer properties override inner ones, and the explicit details dictionary
/// overrides both.
/// </summary>
public static class ErrorDetails
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropertyCache = new();

    /// <summary>Returns the flattened details of <paramref name="error"/> (empty when it carries no data).</summary>
    public static IReadOnlyDictionary<string, object?> Of(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var details = new Dictionary<string, object?>(StringComparer.Ordinal);
        Collect(error, details, new HashSet<Error>(ReferenceEqualityComparer.Instance));
        return details;
    }

    private static void Collect(Error error, Dictionary<string, object?> details, HashSet<Error> visited)
    {
        if (!visited.Add(error))
            return;

        var enriched = error as EnrichedError;
        if (enriched is not null)
            Collect(enriched.Inner, details, visited);

        var nested = new List<Error>();
        var scalars = new List<(string Key, object? Value)>();
        foreach (var property in PropertiesOf(error.GetType()))
        {
            var value = property.GetValue(error);
            if (value is Error nestedError)
            {
                if (enriched is null || !ReferenceEquals(nestedError, enriched.Inner))
                    nested.Add(nestedError);
            }
            else
            {
                scalars.Add((JsonNamingPolicy.CamelCase.ConvertName(property.Name), Unwrap(value)));
            }
        }

        foreach (var nestedError in nested)
            Collect(nestedError, details, visited);
        foreach (var (key, value) in scalars)
            details[key] = value;
        if (enriched is not null)
        {
            foreach (var (key, value) in enriched.Details)
                details[key] = value;
        }
    }

    // OrderId(Guid Value) → the Guid: clients read ids, not { "value": … } wrappers.
    private static object? Unwrap(object? value)
    {
        if (value is null)
            return null;

        for (var type = value.GetType().BaseType; type is not null; type = type.BaseType)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(StronglyTypedId<>))
                return type.GetProperty(nameof(StronglyTypedId<int>.Value))!.GetValue(value);
        }

        return value;
    }

    private static PropertyInfo[] PropertiesOf(Type type) =>
        PropertyCache.GetOrAdd(type, static t => t
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && !IsServiceMember(p))
            .ToArray());

    private static bool IsServiceMember(PropertyInfo property) =>
        property.DeclaringType == typeof(Error)
        || property.DeclaringType == typeof(EnrichedError)
        || property.Name == "EqualityContract";
}
