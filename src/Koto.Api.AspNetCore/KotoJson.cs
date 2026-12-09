using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Koto.Application;
using Koto.Domain;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Strict request binding: the type of a command is its rule of presence. A non-nullable property
/// (<c>string Reason</c>, <c>int Quantity</c>, a constructor parameter without a default) must be in the request and
/// must not be <c>null</c>; a nullable one (<c>string? Note</c>) may be absent. A request that breaks this fails to
/// bind and is answered with <see cref="Errors.General.ValueIsRequired"/> bound to the field — the handler and the
/// domain never see the <c>null</c>.
/// </summary>
public static partial class KotoJson
{
    /// <summary>
    /// Makes <paramref name="options"/> strict when reading: <see cref="JsonSerializerOptions.RespectNullableAnnotations"/>
    /// and <see cref="JsonSerializerOptions.RespectRequiredConstructorParameters"/>. Writing stays lenient: a response
    /// is never refused because a non-nullable property holds <c>null</c>.
    /// </summary>
    /// <param name="options">Options that are not used yet (still mutable).</param>
    /// <param name="boundElsewhere">
    /// Properties the body does not carry because another source fills them (FastEndpoints binds route parameters
    /// after the body): <c>(declaring type, property name) =&gt; true</c> keeps such a property optional in the body.
    /// </param>
    public static JsonSerializerOptions UseStrictBinding(
        this JsonSerializerOptions options,
        Func<Type, string, bool>? boundElsewhere = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.RespectNullableAnnotations = true;
        options.RespectRequiredConstructorParameters = true;
        var resolver = options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
        options.TypeInfoResolver = resolver.WithAddedModifier(info => Relax(info, boundElsewhere));
        return options;
    }

    private static void Relax(JsonTypeInfo info, Func<Type, string, bool>? boundElsewhere)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
            return;
        foreach (var property in info.Properties)
        {
            // Strict on read only: writing a null into a response is the response's business.
            if (!property.PropertyType.IsValueType || Nullable.GetUnderlyingType(property.PropertyType) is not null)
                property.IsGetNullable = true;

            if (boundElsewhere is not null
                && property.AttributeProvider is MemberInfo member
                && boundElsewhere(info.Type, member.Name))
            {
                property.IsRequired = false;
                if (!property.PropertyType.IsValueType || Nullable.GetUnderlyingType(property.PropertyType) is not null)
                    property.IsSetNullable = true;
            }
        }
    }

    /// <summary>
    /// The values a strict read found missing or <c>null</c>, as <c>general.value.is-required</c> errors bound to
    /// their fields (<c>name</c>, <c>lines[0].sku</c>); <c>null</c> when <paramref name="exception"/> is about something
    /// else (a malformed document, a number where a string was expected).
    /// </summary>
    public static IReadOnlyList<EnrichedError>? MissingValues(JsonException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return MissingValues(exception.Message, exception.Path);
    }

    // MVC keeps only the serializer's message and the path (its model-state key).
    internal static IReadOnlyList<EnrichedError>? MissingValues(string message, string? path)
    {
        var at = FieldOf(path);

        if (message.Contains("missing required properties", StringComparison.Ordinal))
        {
            var list = message[(message.IndexOf("including:", StringComparison.Ordinal) is var i and >= 0 ? i : 0)..];
            var names = Quoted().Matches(list).Select(m => m.Groups[1].Value).ToArray();
            if (names.Length == 0)
                return null;
            return names.Select(name => Required(at is null ? name : $"{at}.{name}")).ToArray();
        }

        if (at is not null
            && (message.Contains("doesn't allow null values", StringComparison.Ordinal)
                || message.Contains("doesn't allow setting null values", StringComparison.Ordinal)))
        {
            return [Required(at)];
        }

        return null;
    }

    private static EnrichedError Required(string field) =>
        EnrichedError.From(new Errors.General.ValueIsRequired()) with { Field = field };

    // "$" → null, "$.lines[0].sku" → "lines[0].sku"
    private static string? FieldOf(string? path)
    {
        if (string.IsNullOrEmpty(path) || path == "$")
            return null;
        return path.StartsWith("$.", StringComparison.Ordinal) ? path[2..] : path.TrimStart('$');
    }

    [GeneratedRegex("'([^']+)'")]
    private static partial Regex Quoted();
}
