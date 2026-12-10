using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Koto.Application;
using Koto.Domain;

namespace Koto.Testing.Architecture;

/// <summary>
/// Checks that the domain events of a service survive a durable queue (ADR-036). An in-process handler receives the
/// event from memory most of the time, but after a restart or for a delayed retry the message is read back from
/// storage: an event that does not deserialize, or comes back with a value lost, is a fact lost. One test covers the
/// whole domain:
/// <code>
/// [Fact]
/// public void Domain_events_survive_the_queue() =>
///     DomainEvents.ShouldSurviveTheQueue(typeof(Account).Assembly);
/// </code>
/// </summary>
public static class DomainEvents
{
    private const int MaxDepth = 6;

    private static readonly JsonSerializerOptions Json = DomainEventJson.Configure(new JsonSerializerOptions());

    /// <summary>
    /// Builds a sample of every concrete domain event in <paramref name="domain"/> (except those marked
    /// <see cref="NotPublishedAttribute"/>: they never travel), writes it with the JSON settings Koto gives Wolverine
    /// (<see cref="DomainEventJson"/>), reads it back and compares. Every value of the sample is filled, so a value
    /// that does not come back shows up as a difference.
    /// </summary>
    /// <param name="domain">The assembly with the domain events, e.g. <c>typeof(Account).Assembly</c>.</param>
    /// <exception cref="InvalidOperationException">Some events do not survive; the message lists each with what was written and what came back.</exception>
    public static void ShouldSurviveTheQueue(Assembly domain)
    {
        ArgumentNullException.ThrowIfNull(domain);

        var problems = new List<string>();
        foreach (var eventType in EventTypes(domain))
        {
            if (Check(eventType) is { } problem)
                problems.Add($"- {eventType.FullName}: {problem}");
        }

        if (problems.Count == 0)
            return;

        throw new InvalidOperationException(
            "These domain events do not survive a durable queue: after a restart or a delayed retry their handler would " +
            "get them broken or not at all.\n" + string.Join("\n", problems) +
            "\nKeep the state of a value object in properties (a private setter, init or a get-only auto-property is " +
            "fine; a private field is not), or carry primitives and ids in the event.");
    }

    private static IEnumerable<Type> EventTypes(Assembly domain)
    {
        Type[] types;
        try
        {
            types = domain.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.OfType<Type>().ToArray();
        }

        return types
            .Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }
                        && typeof(IDomainEvent).IsAssignableFrom(t)
                        && !t.IsDefined(typeof(NotPublishedAttribute), inherit: false))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);
    }

    private static string? Check(Type eventType)
    {
        object sample;
        try
        {
            sample = Sample(eventType, 0)
                     ?? throw new InvalidOperationException("no sample could be built");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"cannot build a sample to check ({Inner(ex).Message})";
        }

        string written;
        try
        {
            written = JsonSerializer.Serialize(sample, eventType, Json);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return $"cannot be written ({ex.Message})";
        }

        try
        {
            var read = JsonSerializer.Deserialize(written, eventType, Json);
            var again = JsonSerializer.Serialize(read, eventType, Json);
            return string.Equals(written, again, StringComparison.Ordinal)
                ? null
                : $"comes back changed.\n    written: {written}\n    read:    {again}";
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException
                                       or TargetInvocationException)
        {
            return $"cannot be read back ({Inner(ex).Message})";
        }
    }

    private static Exception Inner(Exception ex) => ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;

    // ── Samples: every value filled and different from its default ──

    private static object? Sample(Type type, int depth)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return Sample(underlying, depth);
        if (Simple(type) is { } simple)
            return simple;
        if (depth > MaxDepth)
            return null;
        if (type.IsArray)
        {
            var array = Array.CreateInstance(type.GetElementType()!, 1);
            array.SetValue(Sample(type.GetElementType()!, depth + 1), 0);
            return array;
        }

        if (Collection(type, depth) is { } collection)
            return collection;
        if (type.IsAbstract || type.IsInterface)
            return null;

        var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .Where(c => !IsCopyConstructor(c, type))
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault();
        if (constructor is not null)
        {
            var instance = constructor.Invoke(
                constructor.GetParameters().Select(p => Sample(p.ParameterType, depth + 1)).ToArray());
            FillUnsetProperties(instance, depth);
            return instance;
        }

        if (type.IsValueType)
            return Activator.CreateInstance(type);

        // A value object with a private constructor: build it the way the serializer will restore it, then give
        // every stored value a sample. Private fields too: a value hidden there must show up as lost.
        var restored = RuntimeHelpers.GetUninitializedObject(type);
        for (var owner = type; owner is not null && owner != typeof(object); owner = owner.BaseType)
        {
            foreach (var field in owner.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType != typeof(object) && Sample(field.FieldType, depth + 1) is { } value)
                    field.SetValue(restored, value);
            }
        }

        return restored;
    }

    // Init-only properties the constructor did not take (EventId of DomainEvent keeps its own lazily made value).
    private static void FillUnsetProperties(object instance, int depth)
    {
        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.SetMethod is not { IsPublic: true } || property.GetIndexParameters().Length > 0)
                continue;
            var current = property.GetValue(instance);
            if (current is null || Equals(current, DefaultOf(property.PropertyType)))
            {
                if (Sample(property.PropertyType, depth + 1) is { } value)
                    property.SetValue(instance, value);
            }
        }
    }

    private static object? DefaultOf(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;

    private static bool IsCopyConstructor(ConstructorInfo constructor, Type type) =>
        constructor.GetParameters() is [{ } only] && only.ParameterType == type;

    private static readonly DateTimeOffset SampleMoment = new(2026, 12, 11, 10, 30, 15, TimeSpan.Zero);

    private static object? Simple(Type type)
    {
        if (type == typeof(string)) return "sample";
        if (type == typeof(bool)) return true;
        if (type == typeof(Guid)) return new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff");
        if (type == typeof(DateTimeOffset)) return SampleMoment;
        if (type == typeof(DateTime)) return SampleMoment.UtcDateTime;
        if (type == typeof(DateOnly)) return DateOnly.FromDateTime(SampleMoment.UtcDateTime);
        if (type == typeof(TimeOnly)) return TimeOnly.FromDateTime(SampleMoment.UtcDateTime);
        if (type == typeof(TimeSpan)) return TimeSpan.FromMinutes(7);
        if (type == typeof(char)) return 's';
        if (type.IsEnum)
        {
            var values = Enum.GetValues(type);
            return values.Length > 0 ? values.GetValue(values.Length - 1) : Activator.CreateInstance(type);
        }

        if (type.IsPrimitive || type == typeof(decimal))
            return Convert.ChangeType(7, type, System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    private static object? Collection(Type type, int depth)
    {
        if (!type.IsGenericType || !typeof(IEnumerable).IsAssignableFrom(type) && !type.IsInterface)
            return null;

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments();
        if (arguments.Length == 2 && type.GetInterfaces().Append(type).Any(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() is var d
                && (d == typeof(IDictionary<,>) || d == typeof(IReadOnlyDictionary<,>))))
        {
            var dictionary = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments))!;
            if (Sample(arguments[0], depth + 1) is { } key)
                dictionary[key] = Sample(arguments[1], depth + 1);
            return type.IsInstanceOfType(dictionary) ? dictionary : null;
        }

        if (arguments.Length != 1)
            return null;

        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(arguments))!;
        list.Add(Sample(arguments[0], depth + 1));
        if (type.IsInstanceOfType(list))
            return list;
        if (definition == typeof(HashSet<>) || definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>))
            return Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(arguments), list);
        return null;
    }
}
