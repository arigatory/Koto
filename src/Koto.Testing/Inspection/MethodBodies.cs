using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace Koto.Testing.Inspection;

/// <summary>One instruction of a method body, with what it refers to already resolved.</summary>
/// <param name="OpCode">The instruction.</param>
/// <param name="Member">The method, constructor, field or type it names (calls, <c>newobj</c>, <c>ldftn</c>, <c>ldtoken</c>), if any.</param>
/// <param name="Text">The string it loads (<c>ldstr</c>), if any.</param>
/// <param name="Local">The local variable it loads or stores (<c>ldloc</c>, <c>ldloca</c>, <c>stloc</c>), if any.</param>
internal readonly record struct Instruction(OpCode OpCode, MemberInfo? Member, string? Text, int? Local = null)
{
    /// <summary>
    /// Where the instruction keeps a value it stores: a local variable or a field — an <c>async</c> method keeps its
    /// locals in fields of its state machine. <c>null</c> for anything else.
    /// </summary>
    public object? Stores =>
        OpCode == OpCodes.Stfld ? Member
        : Local is { } local && OpCode.Name!.StartsWith("stloc", StringComparison.Ordinal) ? local
        : null;

    /// <summary>The local variable or field the instruction reads (or takes the address of); <c>null</c> for anything else.</summary>
    public object? Loads =>
        OpCode == OpCodes.Ldfld || OpCode == OpCodes.Ldflda ? Member
        : Local is { } local && OpCode.Name!.StartsWith("ldloc", StringComparison.Ordinal) ? local
        : null;

    /// <summary>A call, a constructor call or a pointer to a method (a lambda or a method group handed on).</summary>
    public bool Invokes => Member is MethodBase
        && (OpCode == OpCodes.Call || OpCode == OpCodes.Callvirt || OpCode == OpCodes.Newobj
            || OpCode == OpCodes.Ldftn || OpCode == OpCodes.Ldvirtftn);
}

/// <summary>
/// Reads compiled method bodies, so tests can see what code does without a compiler: which constructors it calls,
/// which methods it hands on. Reflection only; nothing is executed.
/// </summary>
internal static class MethodBodies
{
    private static readonly Dictionary<short, OpCode> OneByte = [];
    private static readonly Dictionary<short, OpCode> TwoByte = [];

    private const BindingFlags Everything =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    static MethodBodies()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var code = (OpCode)field.GetValue(null)!;
            if (code.Size == 1) OneByte[code.Value] = code;
            else TwoByte[(short)(code.Value & 0xff)] = code;
        }
    }

    /// <summary>
    /// The method a body really lives in: an <c>async</c> method or an iterator keeps its code in the
    /// <c>MoveNext</c> of a compiler-generated state machine.
    /// </summary>
    public static MethodBase Body(MethodBase method)
    {
        var machine = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
                      ?? method.GetCustomAttribute<IteratorStateMachineAttribute>()?.StateMachineType
                      ?? method.GetCustomAttribute<AsyncIteratorStateMachineAttribute>()?.StateMachineType;
        return machine?.GetMethod("MoveNext", Everything) ?? method;
    }

    /// <summary>
    /// The definition behind a constructed generic method (<c>Create&lt;int&gt;</c> → <c>Create&lt;T&gt;</c>): the
    /// one that has a body to read.
    /// </summary>
    public static MethodBase Definition(MethodBase method)
    {
        if (!method.IsGenericMethod && method.DeclaringType is not { IsConstructedGenericType: true })
            return method;
        try
        {
            return method.Module.ResolveMethod(method.MetadataToken) ?? method;
        }
        catch (ArgumentException)
        {
            return method;
        }
    }

    /// <summary>Every method and constructor a type declares, its static constructor included.</summary>
    public static IEnumerable<MethodBase> DeclaredBy(Type type) =>
        type.GetConstructors(Everything).Cast<MethodBase>().Concat(type.GetMethods(Everything));

    /// <summary>The instructions of <paramref name="method"/>; nothing for an abstract or extern method.</summary>
    public static IEnumerable<Instruction> Read(MethodBase method)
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

            MemberInfo? member = null;
            string? text = null;
            int? local = ShortLocal(code);
            switch (code.OperandType)
            {
                case OperandType.ShortInlineVar when code.Name!.Contains("loc", StringComparison.Ordinal):
                    local = il[at];
                    break;
                case OperandType.InlineVar when code.Name!.Contains("loc", StringComparison.Ordinal):
                    local = BitConverter.ToUInt16(il, at);
                    break;
                case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                    member = Resolve(method.Module, BitConverter.ToInt32(il, at), typeArguments, methodArguments);
                    break;
                case OperandType.InlineString:
                    text = method.Module.ResolveString(BitConverter.ToInt32(il, at));
                    break;
            }

            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, at)),
                _ => 4,
            };

            yield return new Instruction(code, member, text, local);
        }
    }

    // ldloc.0 … stloc.3 name their local in the opcode.
    private static int? ShortLocal(OpCode code) =>
        code.Name is { Length: 7 } name && (name.StartsWith("ldloc.", StringComparison.Ordinal) || name.StartsWith("stloc.", StringComparison.Ordinal))
        && char.IsDigit(name[6])
            ? name[6] - '0'
            : null;

    private static MemberInfo? Resolve(Module module, int token, Type[]? typeArguments, Type[]? methodArguments)
    {
        try
        {
            return module.ResolveMember(token, typeArguments, methodArguments);
        }
        catch (Exception ex) when (ex is ArgumentException or TypeLoadException or FileNotFoundException or FileLoadException
                                       or BadImageFormatException or MissingMemberException)
        {
            // A reference to an assembly that is not there, or to a member it no longer has: nothing to follow.
            return null;
        }
    }
}
