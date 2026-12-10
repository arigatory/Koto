using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Koto.Messaging.Wolverine.Inspection;

/// <summary>
/// Reads compiled method bodies at startup, so a check can see what a handler or an aggregate does: which constructors
/// it calls, which methods. Reflection only; nothing is executed. Used by the startup checks of the domain event road
/// (ADR-036).
/// </summary>
internal static class CompiledCode
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OneByte = [];
    private static readonly Dictionary<short, OpCode> TwoByte = [];

    static CompiledCode()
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

    /// <summary>Every method and constructor of <paramref name="type"/> and of its nested (compiler-generated) types.</summary>
    public static IEnumerable<MethodBase> MethodsOf(Type type)
    {
        foreach (var method in type.GetConstructors(Declared).Cast<MethodBase>().Concat(type.GetMethods(Declared)))
            yield return method;
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (var method in MethodsOf(nested))
                yield return method;
        }
    }

    /// <summary>
    /// <paramref name="method"/> and the code it hands its work to: the <c>MoveNext</c> of its async or iterator state
    /// machine and the methods of the compiler-generated types nested in its declaring type (lambdas, local functions).
    /// </summary>
    public static IEnumerable<MethodBase> BodyOf(MethodInfo method)
    {
        yield return method;
        var machine = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                      ?? method.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType;
        if (machine is not null)
        {
            foreach (var inner in MethodsOf(machine))
                yield return inner;
        }

        foreach (var nested in method.DeclaringType!.GetNestedTypes(BindingFlags.NonPublic)
                     .Where(t => t.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) && t != machine))
        {
            foreach (var inner in MethodsOf(nested))
                yield return inner;
        }
    }

    /// <summary>The methods and constructors <paramref name="method"/> calls (<c>call</c>, <c>callvirt</c>, <c>newobj</c>).</summary>
    public static IEnumerable<MethodBase> CallsIn(MethodBase method)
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
            if ((code == OpCodes.Call || code == OpCodes.Callvirt || code == OpCodes.Newobj)
                && Resolve(method.Module, BitConverter.ToInt32(il, at), typeArguments, methodArguments) is { } called)
                yield return called;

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
