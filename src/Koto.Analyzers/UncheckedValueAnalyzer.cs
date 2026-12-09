using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Koto.Analyzers;

/// <summary>
/// <b>KOTO005</b> — <c>.Value</c> of a <c>Result&lt;T&gt;</c> or <c>AppResult&lt;T&gt;</c> is read where the code has not
/// made sure the result succeeded; on a refusal it throws.
/// <para>
/// The check is deliberately simple and local. The value is safe when the read is
/// <list type="bullet">
/// <item><description>after a guard in an enclosing block that leaves on failure:
/// <c>if (x.IsFailure) return x.Errors;</c> (or <c>throw</c>, <c>continue</c>, <c>break</c>);</description></item>
/// <item><description>in the branch of an <c>if</c> or <c>?:</c> that knows it: <c>if (x.IsSuccess) …</c>,
/// <c>x.IsFailure ? … : x.Value</c>;</description></item>
/// <item><description>on the right of <c>x.IsSuccess &amp;&amp; …</c> or <c>x.IsFailure || …</c>.</description></item>
/// </list>
/// Conditions may combine several results with <c>!</c>, <c>&amp;&amp;</c> and <c>||</c>. Anything else — a value read
/// straight off a call, a check written in another way — is reported. Test projects (xUnit, NUnit, MSTest, TUnit)
/// are not checked: a test reads the value it has just arranged.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncheckedValueAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Id of "Value is read without checking the result".</summary>
    public const string UncheckedValueId = "KOTO005";

    private const string Category = "Koto";
    private const string HelpLink = "https://github.com/arigatory/Koto/blob/main/src/Koto.Domain/README.md#analyzers";

    private static readonly string[] TestFrameworks =
        ["xunit", "nunit.framework", "Microsoft.VisualStudio.TestPlatform.TestFramework", "MSTest.TestFramework", "TUnit.Core"];

    private static readonly DiagnosticDescriptor UncheckedValue = new(
        UncheckedValueId,
        title: "Value is read without checking the result",
        messageFormat: "'{0}.Value' is read without checking that '{0}' succeeded, so a refusal would throw here. " +
                       "Check it first: 'if ({0}.IsFailure) return {0}.Errors;'.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A failed result has no value: reading it throws. Leave on failure first, or read the value " +
                     "in the branch that knows the result succeeded.",
        helpLinkUri: HelpLink);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(UncheckedValue);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var resultBase = start.Compilation.GetTypeByMetadataName("Koto.Domain.IResultBase");
            if (resultBase is null) return;
            if (start.Compilation.ReferencedAssemblyNames.Any(reference => TestFrameworks.Any(framework =>
                    reference.Name.StartsWith(framework, StringComparison.OrdinalIgnoreCase))))
                return;

            start.RegisterOperationAction(c => Check(c, resultBase), OperationKind.PropertyReference);
        });
    }

    private static void Check(OperationAnalysisContext context, INamedTypeSymbol resultBase)
    {
        var value = (IPropertyReferenceOperation)context.Operation;
        if (value.Property.Name != "Value" || value.Instance is null || !IsResult(value.Property.ContainingType, resultBase)) return;
        // The result types themselves know when they have a value.
        if (IsResult(context.ContainingSymbol.ContainingType, resultBase)) return;

        var result = Checkable(value.Instance);
        if (result is not null && IsChecked(value, result)) return;

        context.ReportDiagnostic(Diagnostic.Create(UncheckedValue, value.Syntax.GetLocation(), value.Instance.Syntax.ToString()));
    }

    // Walks out from the read and looks for what makes it safe.
    private static bool IsChecked(IOperation read, ISymbol result)
    {
        for (IOperation child = read, parent = read.Parent!; parent is not null; child = parent, parent = parent.Parent!)
        {
            switch (parent)
            {
                case IConditionalOperation branch when child == branch.WhenTrue && Implies(branch.Condition, result, true):
                case IConditionalOperation otherBranch when child == otherBranch.WhenFalse && Implies(otherBranch.Condition, result, false):
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } both
                    when child == both.RightOperand && Implies(both.LeftOperand, result, true):
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } either
                    when child == either.RightOperand && Implies(either.LeftOperand, result, false):
                    return true;
                case IBlockOperation block when GuardedEarlier(block, child, result):
                    return true;
            }
        }

        return false;
    }

    // An earlier statement of the block: `if (<failure>) <leave>;` with no else.
    private static bool GuardedEarlier(IBlockOperation block, IOperation statement, ISymbol result)
    {
        foreach (var earlier in block.Operations)
        {
            if (earlier == statement) return false;
            if (earlier is IConditionalOperation { WhenFalse: null } guard && Leaves(guard.WhenTrue) && Implies(guard.Condition, result, false))
                return true;
        }

        return false;
    }

    private static bool Leaves(IOperation operation) => operation switch
    {
        IReturnOperation or IThrowOperation or IBranchOperation => true,
        IExpressionStatementOperation { Operation: IThrowOperation } => true,
        IBlockOperation block => block.Operations.Length > 0 && Leaves(block.Operations[block.Operations.Length - 1]),
        _ => false,
    };

    // Does `condition` having the value `outcome` mean that `result` succeeded?
    private static bool Implies(IOperation condition, ISymbol result, bool outcome)
    {
        while (condition is IConversionOperation conversion)
            condition = conversion.Operand;

        return condition switch
        {
            IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } negation => Implies(negation.Operand, result, !outcome),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } both =>
                outcome && (Implies(both.LeftOperand, result, true) || Implies(both.RightOperand, result, true)),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } either =>
                !outcome && (Implies(either.LeftOperand, result, false) || Implies(either.RightOperand, result, false)),
            IPropertyReferenceOperation { Property.Name: "IsSuccess" } success =>
                outcome && SymbolEqualityComparer.Default.Equals(Checkable(success.Instance), result),
            IPropertyReferenceOperation { Property.Name: "IsFailure" } failure =>
                !outcome && SymbolEqualityComparer.Default.Equals(Checkable(failure.Instance), result),
            _ => false,
        };
    }

    // A result that can be checked before it is read: a variable, a parameter, a field or a property of this object.
    // A value read straight off a call cannot have been checked.
    private static ISymbol? Checkable(IOperation? instance)
    {
        while (instance is IConversionOperation conversion)
            instance = conversion.Operand;

        return instance switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation } field => field.Field,
            IPropertyReferenceOperation { Instance: null or IInstanceReferenceOperation } property => property.Property,
            _ => null,
        };
    }

    private static bool IsResult(ITypeSymbol? type, INamedTypeSymbol resultBase) =>
        type is not null
        && (SymbolEqualityComparer.Default.Equals(type, resultBase)
            || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, resultBase)));
}
