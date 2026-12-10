using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Koto.Application;
using Koto.Domain;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Strict request binding: the type of a command is its rule of presence. A non-nullable value (<c>string Reason</c>,
/// <c>int Quantity</c> as a constructor parameter without a default, a <c>required</c> property, a non-nullable
/// <c>init</c> property that would stay <c>null</c>, an element of <c>List&lt;string&gt;</c>, a value of
/// <c>Dictionary&lt;string, string&gt;</c>) must be in the request
/// and must not be <c>null</c>; a nullable one (<c>string? Note</c>, <c>int? Copies</c>, <c>List&lt;string?&gt;</c>) may be
/// absent — with or without <c>= null</c>. A request that breaks this fails to bind and is answered with
/// <see cref="Errors.General.ValueIsRequired"/> bound to the field (<c>note</c>, <c>tags[1]</c>, <c>lines[0].sku</c>) — the
/// handler and the domain never see the <c>null</c>.
/// </summary>
public static partial class KotoJson
{
    // Thrown by the post-read check; MissingValues recognises it by this prefix.
    private const string NullValuesMessage = "Strict binding: these values are null or missing, which their type does not allow:";

    /// <summary>
    /// Makes <paramref name="options"/> strict when reading: <see cref="JsonSerializerOptions.RespectNullableAnnotations"/>,
    /// <see cref="JsonSerializerOptions.RespectRequiredConstructorParameters"/> for non-nullable parameters, and a check
    /// after each object is read (non-nullable properties outside the constructor, elements of collections). Writing
    /// stays lenient: a response is never refused because a non-nullable property holds <c>null</c>.
    /// </summary>
    /// <param name="options">Options that are not used yet (still mutable).</param>
    /// <param name="boundElsewhere">
    /// Properties the body does not carry because another source fills them (FastEndpoints binds route and query
    /// parameters after the body): <c>(declaring type, property name) =&gt; true</c> keeps such a property optional in the body.
    /// </param>
    public static JsonSerializerOptions UseStrictBinding(
        this JsonSerializerOptions options,
        Func<Type, string, bool>? boundElsewhere = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.RespectNullableAnnotations = true;
        options.RespectRequiredConstructorParameters = true;
        var resolver = options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
        options.TypeInfoResolver = resolver.WithAddedModifier(info => MakeStrict(info, boundElsewhere));
        return options;
    }

    private static void MakeStrict(JsonTypeInfo info, Func<Type, string, bool>? boundElsewhere)
    {
        if (info.Kind != JsonTypeInfoKind.Object)
            return;

        var checks = new List<(string Name, Func<object, object?> Get, bool Self, bool Elements)>();
        var nullability = new NullabilityInfoContext();
        foreach (var property in info.Properties)
        {
            var canHoldNull = !property.PropertyType.IsValueType || Nullable.GetUnderlyingType(property.PropertyType) is not null;
            // Strict on read only: writing a null into a response is the response's business.
            if (canHoldNull)
                property.IsGetNullable = true;

            var member = property.AttributeProvider as MemberInfo;
            if (boundElsewhere is not null && member is not null && boundElsewhere(info.Type, member.Name))
            {
                property.IsRequired = false;
                if (canHoldNull)
                    property.IsSetNullable = true;
                continue;
            }

            // string? Note: the type says it may be absent, a default value is not needed to say it again.
            if (property.AssociatedParameter is { IsNullable: true, HasDefaultValue: false })
                property.IsRequired = false;

            if (property.Get is not { } get || member is not PropertyInfo clrProperty)
                continue;
            var state = nullability.Create(clrProperty);
            // A non-nullable property outside the constructor (init, set) keeps whatever its initializer left when
            // the body leaves it out: = default! is a null the type does not allow.
            var self = property.AssociatedParameter is null && !property.PropertyType.IsValueType
                && state.WriteState == NullabilityState.NotNull;
            var elements = ElementNullability(property.PropertyType, state) == NullabilityState.NotNull;
            if (self || elements)
                checks.Add((property.Name, get, self, elements));
        }

        if (checks.Count == 0)
            return;
        var previous = info.OnDeserialized;
        info.OnDeserialized = value =>
        {
            previous?.Invoke(value);
            ThrowOnNulls(value, checks);
        };
    }

    // List<string>, string[], IReadOnlyList<Line>, Dictionary<string, string>: is null allowed as an element (a value)?
    // Unknown for anything else.
    private static NullabilityState ElementNullability(Type type, NullabilityInfo state)
    {
        if (type == typeof(string))
            return NullabilityState.Unknown;
        if (type.IsArray)
        {
            var element = type.GetElementType()!;
            return element.IsValueType ? NullabilityState.Unknown : state.ElementType?.ReadState ?? NullabilityState.Unknown;
        }

        // Dictionary<string, string>: the values.
        if (type.IsGenericType && type.GetGenericArguments() is [_, var value] && !value.IsValueType
            && typeof(System.Collections.IDictionary).IsAssignableFrom(type))
        {
            return state.GenericTypeArguments is [_, var values] ? values.ReadState : NullabilityState.Unknown;
        }

        if (type.IsGenericType && type.GetGenericArguments() is [var argument] && !argument.IsValueType
            && typeof(IEnumerable<>).MakeGenericType(argument).IsAssignableFrom(type))
        {
            return state.GenericTypeArguments is [var element] ? element.ReadState : NullabilityState.Unknown;
        }

        return NullabilityState.Unknown;
    }

    private static void ThrowOnNulls(object value, List<(string Name, Func<object, object?> Get, bool Self, bool Elements)> checks)
    {
        List<string>? nulls = null;
        foreach (var (name, get, self, elements) in checks)
        {
            var current = get(value);
            if (current is null)
            {
                if (self)
                    (nulls ??= []).Add(name);
                continue;
            }

            if (!elements)
                continue;
            if (current is System.Collections.IDictionary dictionary)
            {
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                {
                    if (entry.Value is null)
                        (nulls ??= []).Add($"{name}[{entry.Key}]");
                }

                continue;
            }

            if (current is not System.Collections.IEnumerable items)
                continue;
            var index = 0;
            foreach (var item in items)
            {
                if (item is null)
                    (nulls ??= []).Add($"{name}[{index}]");
                index++;
            }
        }

        if (nulls is not null)
            throw new JsonException($"{NullValuesMessage} {string.Join(", ", nulls.Select(n => $"'{n}'"))}.");
    }

    /// <summary>
    /// What a failed read of a request body answers, the same for every host (FastEndpoints, Minimal API, MVC):
    /// values strict binding found missing or <c>null</c> are <c>general.value.is-required</c> errors bound to their
    /// fields (<c>name</c>, <c>lines[0].sku</c>); a value of the wrong type is <see cref="RequestIsMalformed"/> bound to its
    /// field; a document that is not JSON at all (cut off, a stray comma) is <see cref="RequestIsMalformed"/> without a
    /// field — the place the reader stopped at is not the client's mistake.
    /// </summary>
    public static IReadOnlyList<EnrichedError> ErrorsFor(JsonException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // The reader's own failures (JsonReaderException) arrive wrapped, with the path where it stopped.
        var brokenDocument = exception.InnerException is JsonException || exception.GetType() != typeof(JsonException);
        return brokenDocument
            ? [Malformed(field: null)]
            : MissingValues(exception.Message, exception.Path) ?? [Malformed(FieldOf(exception.Path))];
    }

    // MVC keeps only the serializer's message and the path (its model-state key).
    internal static IReadOnlyList<EnrichedError> ErrorsFor(string message, string? path)
    {
        if (MissingValues(message, path) is { } missing)
            return missing;
        var wrongType = message.StartsWith("The JSON value could not be converted", StringComparison.Ordinal);
        return [Malformed(wrongType ? FieldOf(path) : null)];
    }

    internal static EnrichedError Malformed(string? field)
    {
        var error = EnrichedError.From(new RequestIsMalformed(field is null
            ? "The request body is not valid JSON."
            : "The value is not of the expected type."));
        return field is null ? error : error with { Field = field };
    }

    private static IReadOnlyList<EnrichedError>? MissingValues(string message, string? path)
    {
        var at = FieldOf(path);

        if (message.StartsWith(NullValuesMessage, StringComparison.Ordinal)
            || message.Contains("missing required properties", StringComparison.Ordinal))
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
