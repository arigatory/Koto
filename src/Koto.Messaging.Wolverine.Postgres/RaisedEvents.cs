using System.Reflection;
using System.Reflection.Emit;
using Koto.Domain;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Which domain events a type creates, read from its compiled code (<c>newobj</c> of an <see cref="IDomainEvent"/>
/// constructor), lambdas, local functions and async state machines included. Used once at startup by
/// <see cref="DomainEventRoutesCheck"/> to tell the events of event-sourced aggregates — they stay in their stream —
/// from the events an EF Core aggregate publishes.
/// </summary>
internal static class RaisedEvents
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OneByte = [];
    private static readonly Dictionary<short, OpCode> TwoByte = [];

    static RaisedEvents()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var code = (OpCode)field.GetValue(null)!;
            if (code.Size == 1)
                OneByte[code.Value] = code;
            else
                TwoByte[(short)(code.Value & 0xff)] = code;
        }
    }

    /// <summary>The domain event types whose constructors <paramref name="type"/> (and its nested types) call.</summary>
    public static IEnumerable<Type> By(Type type)
    {
        var found = new HashSet<Type>();
        Collect(type, found);
        return found;
    }

    private static void Collect(Type type, HashSet<Type> found)
    {
        foreach (var method in type.GetConstructors(Declared).Cast<MethodBase>().Concat(type.GetMethods(Declared)))
        {
            foreach (var created in Created(method))
            {
                if (typeof(IDomainEvent).IsAssignableFrom(created))
                    found.Add(created);
            }
        }

        // Lambdas, local functions, iterators and async methods live in compiler-generated nested types.
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            Collect(nested, found);
    }

    private static IEnumerable<Type> Created(MethodBase method)
    {
        byte[]? il;
        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or BadImageFormatException)
        {
            il = null;
        }

        if (il is null)
            yield break;

        var typeArguments = method.DeclaringType is { IsGenericType: true } owner ? owner.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
        for (var at = 0; at < il.Length;)
        {
            var code = il[at] == 0xFE ? TwoByte[il[++at]] : OneByte[il[at]];
            at++;
            if (code == OpCodes.Newobj && Resolve(method.Module, BitConverter.ToInt32(il, at), typeArguments, methodArguments)
                    is ConstructorInfo { DeclaringType: { } created })
                yield return created;

            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, at)),
                _ => 4,
            };
        }
    }

    private static MethodBase? Resolve(Module module, int token, Type[]? typeArguments, Type[]? methodArguments)
    {
        try
        {
            return module.ResolveMethod(token, typeArguments, methodArguments);
        }
        catch (Exception ex) when (ex is ArgumentException or TypeLoadException or FileNotFoundException or FileLoadException
                                       or BadImageFormatException or MissingMemberException)
        {
            return null;
        }
    }
}
