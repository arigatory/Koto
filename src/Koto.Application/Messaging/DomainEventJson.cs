using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Koto.Application;

/// <summary>
/// JSON settings under which a domain event survives a durable queue (ADR-036). A value object written by the Koto
/// recipe has a private constructor and a factory that parses; System.Text.Json cannot build such a type and the
/// message went to the dead letter queue the first time it was read back from storage (after a restart, a delayed
/// retry). With these settings the serializer restores it the way it was saved: the object is created without its
/// constructor (or with its private parameterless one) and its properties are set through their private setters or
/// backing fields. The factory does not run: the value was valid when the event was raised.
/// <para>
/// Only types System.Text.Json cannot construct are touched (no public constructor); records with a public
/// constructor, primitives and collections keep the default contract. <c>UseKotoInProcessMessaging</c> applies these
/// settings to Wolverine's serializer; <c>DomainEvents.ShouldSurviveTheQueue</c> in <c>Koto.Testing</c> checks every
/// event against them.
/// </para>
/// </summary>
public static class DomainEventJson
{
    private static readonly ConcurrentDictionary<Type, bool> Restorable = new();

    /// <summary>Adds the restoring rule to <paramref name="options"/> and returns them.</summary>
    public static JsonSerializerOptions Configure(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(Restore);
        return options;
    }

    private static void Restore(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || info.CreateObject is not null || !IsRestorable(info.Type))
            return;

        var type = info.Type;
        var parameterless = type.GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes);
        info.CreateObject = parameterless is not null
            ? () => parameterless.Invoke(null)
            : () => RuntimeHelpers.GetUninitializedObject(type);

        foreach (var property in info.Properties)
        {
            if (property.Set is null && Writer(type, property) is { } write)
                property.Set = write;
        }
    }

    // A class nobody outside can construct: System.Text.Json would refuse it.
    private static bool IsRestorable(Type type) =>
        Restorable.GetOrAdd(type, t =>
            t is { IsClass: true, IsAbstract: false }
            && !t.IsArray
            && t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Length == 0);

    private static Action<object, object?>? Writer(Type type, JsonPropertyInfo property)
    {
        if (property.AttributeProvider is not PropertyInfo clr)
            return null;

        if (clr.GetSetMethod(nonPublic: true) is { } setter)
            return (target, value) => setter.Invoke(target, [value]);

        // A get-only auto-property: its compiler-generated field.
        for (var owner = type; owner is not null; owner = owner.BaseType)
        {
            if (owner.GetField($"<{clr.Name}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance) is { } field)
                return field.SetValue;
        }

        return null; // computed (IsZero => Amount == 0): nothing to restore
    }
}
