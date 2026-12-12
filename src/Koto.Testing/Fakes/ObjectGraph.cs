using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Koto.Testing.Fakes;

/// <summary>
/// Copies and compares object graphs field by field — how the in-memory store gives every unit of work its own
/// copy of an aggregate, the way a database does when it loads a row. The copy needs nothing from the domain: no
/// public constructor, no setters, no serializer contract — private fields, collections and value objects with
/// private constructors are copied as they are.
/// </summary>
internal static class ObjectGraph
{
    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly ConcurrentDictionary<Type, FieldInfo[]> Fields = new();

    /// <summary>A copy of <paramref name="source"/> that shares nothing mutable with it.</summary>
    public static T Copy<T>(T source)
        where T : class =>
        (T)Copy(source, new Dictionary<object, object>(ReferenceEqualityComparer.Instance))!;

    /// <summary>Whether the two graphs hold the same data, field by field.</summary>
    public static bool Same(object? left, object? right) =>
        Same(left, right, new HashSet<(object, object)>(PairComparer.Instance));

    private static object? Copy(object? source, Dictionary<object, object> copies)
    {
        if (source is null) return null;
        var type = source.GetType();
        if (IsShared(type)) return source;
        if (copies.TryGetValue(source, out var known)) return known;

        if (source is Array array)
        {
            var copy = (Array)array.Clone();
            copies[source] = copy;
            if (!IsShared(type.GetElementType()!) && array.Rank == 1)
            {
                for (var i = 0; i < array.Length; i++)
                    copy.SetValue(Copy(array.GetValue(i), copies), i);
            }

            return copy;
        }

        var target = RuntimeHelpers.GetUninitializedObject(type);
        copies[source] = target;
        foreach (var field in FieldsOf(type))
            field.SetValue(target, Copy(field.GetValue(source), copies));
        return target;
    }

    private static bool Same(object? left, object? right, HashSet<(object, object)> compared)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return false;
        var type = left.GetType();
        if (type != right.GetType()) return false;
        if (IsShared(type)) return type.IsValueType || type == typeof(string) ? left.Equals(right) : false;
        if (!compared.Add((left, right))) return true;

        if (left is Array leftArray)
        {
            var rightArray = (Array)right;
            if (leftArray.Length != rightArray.Length) return false;
            var leftItems = leftArray.Cast<object?>().ToList();
            var rightItems = rightArray.Cast<object?>().ToList();
            return leftItems.Zip(rightItems).All(pair => Same(pair.First, pair.Second, compared));
        }

        return FieldsOf(type).All(field => Same(field.GetValue(left), field.GetValue(right), compared));
    }

    // Values that need no copy: primitives and other immutable framework values, strings, types, delegates, and
    // comparers (stateless by contract — a dictionary may hold one it checks by reference).
    private static bool IsShared(Type type) =>
        type.IsPrimitive || type.IsEnum || type.IsPointer
        || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset)
        || type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(DateOnly) || type == typeof(TimeOnly)
        || typeof(Type).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type) || typeof(MemberInfo).IsAssignableFrom(type)
        || typeof(IEqualityComparer).IsAssignableFrom(type) || typeof(IComparer).IsAssignableFrom(type)
        || type.GetInterfaces().Any(contract => contract.IsGenericType
            && (contract.GetGenericTypeDefinition() == typeof(IEqualityComparer<>) || contract.GetGenericTypeDefinition() == typeof(IComparer<>)));

    private static FieldInfo[] FieldsOf(Type type) =>
        Fields.GetOrAdd(type, static type =>
        {
            var fields = new List<FieldInfo>();
            for (var current = type; current is not null; current = current.BaseType)
                fields.AddRange(current.GetFields(InstanceFields | BindingFlags.DeclaredOnly));
            return [.. fields];
        });

    private sealed class PairComparer : IEqualityComparer<(object, object)>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals((object, object) x, (object, object) y) => ReferenceEquals(x.Item1, y.Item1) && ReferenceEquals(x.Item2, y.Item2);

        public int GetHashCode((object, object) pair) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(pair.Item1), RuntimeHelpers.GetHashCode(pair.Item2));
    }
}
