using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Koto.Analyzers;

/// <summary>
/// <b>KOTO005</b> — <c>.Value</c> of a <c>Result&lt;T&gt;</c> or <c>AppResult&lt;T&gt;</c> is read where the code has not
/// made sure the result succeeded; on a refusal it throws.
/// <para>
/// The check is local: it looks at the code around the read. The value is safe when the read is
/// <list type="bullet">
/// <item><description>after a guard in an enclosing block that leaves on failure:
/// <c>if (x.IsFailure) return x.Errors;</c> (or <c>throw</c>, <c>continue</c>, <c>break</c>);</description></item>
/// <item><description>in the branch of an <c>if</c>, a <c>?:</c> or a <c>switch</c> arm that knows it:
/// <c>if (x.IsSuccess) …</c>, <c>x.IsFailure ? … : x.Value</c>, <c>x.IsSuccess switch { true =&gt; x.Value, … }</c>;</description></item>
/// <item><description>on the right of <c>x.IsSuccess &amp;&amp; …</c> or <c>x.IsFailure || …</c>;</description></item>
/// <item><description>in a property pattern after the check: <c>x is { IsSuccess: true, Value: var v }</c>;</description></item>
/// <item><description>in a LINQ step after <c>.Where(r =&gt; r.IsSuccess)</c>.</description></item>
/// </list>
/// Conditions may combine several results with <c>!</c>, <c>&amp;&amp;</c>, <c>||</c> and patterns (<c>is { IsFailure: true }</c>,
/// <c>is not { IsSuccess: true }</c>). A check of <c>Result.Combine(a, b, …)</c> — directly or through a variable
/// it was stored in and never written over — is a check of every part. Anything else is reported. Test projects
/// (xUnit, NUnit, MSTest, TUnit) are not checked: a test reads the value it has just arranged.
/// </para>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UncheckedValueAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Id of "Value is read without checking the result".</summary>
    public const string UncheckedValueId = "KOTO005";

    private const string Category = "Koto";
    private const string HelpLink = "https://github.com/arigatory/Koto/blob/main/src/Koto.Domain/README.md#analyzers";
    private const string Title = "Value is read without checking the result";
    private const string Description = "A failed result has no value: reading it throws. Leave on failure first, or read the value " +
                                       "in the branch that knows the result succeeded.";

    private static readonly string[] TestFrameworks =
        ["xunit", "nunit.framework", "Microsoft.VisualStudio.TestPlatform.TestFramework", "MSTest.TestFramework", "TUnit.Core"];

    // LINQ steps that keep the elements as they are: a filter before them still holds after them.
    private static readonly ImmutableHashSet<string> KeepElements = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "Where", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Skip", "Take", "SkipWhile", "TakeWhile",
        "Distinct", "DistinctBy", "Reverse", "AsEnumerable", "ToList", "ToArray");

    private static readonly DiagnosticDescriptor UncheckedValue = new(
        UncheckedValueId,
        Title,
        messageFormat: "'{0}.Value' is read without checking that '{0}' succeeded, so a refusal would throw here. Check it first: {1}.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: Description,
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor UncheckedExpression = new(
        UncheckedValueId,
        Title,
        messageFormat: "'{0}.Value' is read straight off an expression, so a refusal would throw here. " +
                       "Keep the result in a variable and check it first: 'var result = {1}; {2}', then read 'result.Value'.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: Description,
        helpLinkUri: HelpLink);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(UncheckedValue, UncheckedExpression);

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

            var results = new Results(resultBase, start.Compilation.GetTypeByMetadataName("Koto.Domain.Result"));
            start.RegisterOperationAction(c => Check(c, results), OperationKind.PropertyReference);
        });
    }

    private sealed class Results(INamedTypeSymbol resultBase, INamedTypeSymbol? result)
    {
        public INamedTypeSymbol Base { get; } = resultBase;

        // Koto.Domain.Result, whose static Combine builds a result that succeeds only when every part does.
        public INamedTypeSymbol? Result { get; } = result;

        public bool IsResult(ITypeSymbol? type) =>
            type is not null
            && (SymbolEqualityComparer.Default.Equals(type, Base)
                || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, Base)));
    }

    private static void Check(OperationAnalysisContext context, Results results)
    {
        var value = (IPropertyReferenceOperation)context.Operation;
        if (value.Property.Name != "Value" || value.Instance is null || !results.IsResult(value.Property.ContainingType)) return;
        // The result types themselves know when they have a value.
        if (results.IsResult(context.ContainingSymbol.ContainingType)) return;

        var root = Root(value);
        var checker = new Checker(results, root);
        if (checker.IsChecked(value)) return;

        var answersResult = AnswersResult(context.ContainingSymbol, results);
        var shown = value.Syntax is MemberAccessExpressionSyntax access ? access.Expression : value.Instance.Syntax;
        if (Checker.Checkable(value.Instance) is null)
        {
            var expression = shown is ParenthesizedExpressionSyntax parenthesized ? parenthesized.Expression : shown;
            var leave = answersResult ? "if (result.IsFailure) return result.Errors;" : "if (result.IsFailure) …";
            context.ReportDiagnostic(Diagnostic.Create(UncheckedExpression, value.Syntax.GetLocation(), shown.ToString(), expression.ToString(), leave));
            return;
        }

        var name = shown.ToString();
        var hint = answersResult
            ? $"'if ({name}.IsFailure) return {name}.Errors;'"
            : $"'if ({name}.IsFailure) …' (handle the refusal and leave), or read it in 'if ({name}.IsSuccess)'";
        context.ReportDiagnostic(Diagnostic.Create(UncheckedValue, value.Syntax.GetLocation(), name, hint));
    }

    private static IOperation Root(IOperation operation)
    {
        while (operation.Parent is not null)
            operation = operation.Parent;
        return operation;
    }

    // Does the member return a result (or a task of one), so `return x.Errors;` compiles there?
    private static bool AnswersResult(ISymbol member, Results results)
    {
        var returned = member switch
        {
            IMethodSymbol method => method.ReturnType,
            IPropertySymbol property => property.Type,
            _ => null,
        };
        if (returned is INamedTypeSymbol { IsGenericType: true, Name: "Task" or "ValueTask" } task)
            returned = task.TypeArguments[0];
        return results.IsResult(returned);
    }

    private sealed class Checker(Results results, IOperation root)
    {
        // Walks out from the read and looks for what makes it safe.
        public bool IsChecked(IPropertyReferenceOperation read)
        {
            // `x is { IsSuccess: true, Value: var v }`: the value is read by the pattern, after the check before it.
            if (read.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput })
                return CheckedEarlierInPattern(read);

            var result = Checkable(read.Instance);
            if (result is null) return false;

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
                    case ISwitchExpressionArmOperation arm
                        when child == arm.Value && arm.Parent is ISwitchExpressionOperation choice && Matches(choice.Value, arm.Pattern, result, true):
                        return true;
                    case IBlockOperation block when GuardedEarlier(block, child, result):
                        return true;
                    case IAnonymousFunctionOperation lambda when result is IParameterSymbol parameter
                                                                 && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, lambda.Symbol):
                        return FilteredOnSuccess(lambda);
                }
            }

            return false;
        }

        private bool CheckedEarlierInPattern(IPropertyReferenceOperation read)
        {
            if (read.Parent is not IPropertySubpatternOperation subpattern || subpattern.Parent is not IRecursivePatternOperation pattern)
                return false;

            foreach (var earlier in pattern.PropertySubpatterns)
            {
                if (earlier == subpattern) return false;
                if (Says(earlier) == true) return true;
            }

            return false;
        }

        // An earlier statement of the block: `if (<failure>) <leave>;` with no else.
        private bool GuardedEarlier(IBlockOperation block, IOperation statement, ISymbol result)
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
        private bool Implies(IOperation condition, ISymbol result, bool outcome)
        {
            condition = Unwrapped(condition)!;

            return condition switch
            {
                IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } negation => Implies(negation.Operand, result, !outcome),
                IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } both =>
                    outcome && (Implies(both.LeftOperand, result, true) || Implies(both.RightOperand, result, true)),
                IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } either =>
                    !outcome && (Implies(either.LeftOperand, result, false) || Implies(either.RightOperand, result, false)),
                IPropertyReferenceOperation { Property.Name: "IsSuccess" } success => outcome && Covers(success.Instance, result),
                IPropertyReferenceOperation { Property.Name: "IsFailure" } failure => !outcome && Covers(failure.Instance, result),
                IIsPatternOperation test => Matches(test.Value, test.Pattern, result, outcome),
                _ => false,
            };
        }

        // Does `value` matching `pattern` (or not, by `outcome`) mean that `result` succeeded?
        private bool Matches(IOperation value, IPatternOperation pattern, ISymbol result, bool outcome)
        {
            switch (pattern)
            {
                case INegatedPatternOperation negated:
                    return Matches(value, negated.Pattern, result, !outcome);
                case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And } both when outcome:
                    return Matches(value, both.LeftPattern, result, true) || Matches(value, both.RightPattern, result, true);
                case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } either when !outcome:
                    return Matches(value, either.LeftPattern, result, false) || Matches(value, either.RightPattern, result, false);
                case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: bool constant } }:
                    // `x.IsSuccess is true`, a `switch` arm `true =>` on `x.IsSuccess`.
                    return Implies(value, result, outcome ? constant : !constant);
                case IRecursivePatternOperation properties when Covers(value, result):
                    if (outcome)
                        return properties.PropertySubpatterns.Any(subpattern => Says(subpattern) == true);
                    // Not matching `{ IsFailure: true }` means it succeeded; a pattern of more parts may fail for another reason.
                    return properties.PropertySubpatterns.Length == 1 && properties.DeconstructionSubpatterns.IsEmpty
                           && Says(properties.PropertySubpatterns[0]) == false;
                default:
                    return false;
            }
        }

        // `IsSuccess: true` or `IsFailure: false` says success; `IsSuccess: false` or `IsFailure: true` says failure.
        private static bool? Says(IPropertySubpatternOperation subpattern)
        {
            if (subpattern.Member is not IPropertyReferenceOperation { Property.Name: "IsSuccess" or "IsFailure" } member
                || subpattern.Pattern is not IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: bool constant } })
                return null;
            return member.Property.Name == "IsSuccess" ? constant : !constant;
        }

        // Does `instance` succeeding mean that `result` succeeded? It is the result itself, or Result.Combine(…) of it.
        private bool Covers(IOperation? instance, ISymbol result, int depth = 0)
        {
            instance = Unwrapped(instance);
            if (SymbolEqualityComparer.Default.Equals(Checkable(instance), result)) return true;
            if (depth > 2) return false;

            if (instance is IInvocationOperation { TargetMethod.Name: "Combine" } combine
                && SymbolEqualityComparer.Default.Equals(combine.TargetMethod.ContainingType, results.Result))
            {
                return Parts(combine).Any(part => SymbolEqualityComparer.Default.Equals(Checkable(part), result));
            }

            return instance is ILocalReferenceOperation local && StoredOnce(local.Local) is { } stored && Covers(stored, result, depth + 1);
        }

        // The arguments of Combine, the elements of its params array included.
        private static IEnumerable<IOperation> Parts(IInvocationOperation combine)
        {
            foreach (var argument in combine.Arguments)
            {
                if (Unwrapped(argument.Value) is IArrayCreationOperation { Initializer: { } elements })
                {
                    foreach (var element in elements.ElementValues)
                        yield return element;
                }
                else
                {
                    yield return argument.Value;
                }
            }
        }

        // What a local is initialized with, if nothing writes over it afterwards.
        private IOperation? StoredOnce(ILocalSymbol local)
        {
            IOperation? initializer = null;
            foreach (var operation in root.Descendants())
            {
                switch (operation)
                {
                    case IVariableDeclaratorOperation declarator when SymbolEqualityComparer.Default.Equals(declarator.Symbol, local):
                        initializer = declarator.Initializer?.Value;
                        break;
                    case IAssignmentOperation { Target: ILocalReferenceOperation target } when SymbolEqualityComparer.Default.Equals(target.Local, local):
                    case IArgumentOperation { Parameter.RefKind: not RefKind.None, Value: ILocalReferenceOperation passed }
                        when SymbolEqualityComparer.Default.Equals(passed.Local, local):
                        return null;
                }
            }

            return initializer;
        }

        // `source.Where(r => r.IsSuccess)…Select(r => r.Value)`: the lambda reads an element a filter has let through.
        private bool FilteredOnSuccess(IAnonymousFunctionOperation lambda)
        {
            var up = lambda.Parent;
            while (up is IDelegateCreationOperation or IConversionOperation)
                up = up.Parent;
            var step = up is IArgumentOperation { Parent: IInvocationOperation call } ? call : null;
            for (var source = Source(step); source is IInvocationOperation earlier; source = Source(earlier))
            {
                if (earlier.TargetMethod.Name == "Where" && Predicate(earlier) is { } predicate
                    && predicate.Symbol.Parameters.Length == 1 && Returned(predicate) is { } test
                    && Implies(test, predicate.Symbol.Parameters[0], true))
                {
                    return true;
                }

                if (!KeepElements.Contains(earlier.TargetMethod.Name)) return false;
            }

            return false;
        }

        private static IOperation? Source(IInvocationOperation? call) =>
            call is null ? null
            : Unwrapped(call.TargetMethod.IsExtensionMethod && call.Arguments.Length > 0 ? call.Arguments[0].Value : call.Instance);

        private static IAnonymousFunctionOperation? Predicate(IInvocationOperation call) =>
            call.Arguments.Skip(call.TargetMethod.IsExtensionMethod ? 1 : 0)
                .Select(argument => Unwrapped(argument.Value))
                .Select(argument => argument is IDelegateCreationOperation creation ? creation.Target : argument)
                .OfType<IAnonymousFunctionOperation>()
                .FirstOrDefault();

        private static IOperation? Returned(IAnonymousFunctionOperation lambda) =>
            lambda.Body.Operations.Length == 1 && lambda.Body.Operations[0] is IReturnOperation { ReturnedValue: { } returned } ? returned : null;

        // A result that can be checked before it is read: a variable, a parameter, a field or a property of this object.
        // A value read straight off a call cannot have been checked.
        public static ISymbol? Checkable(IOperation? instance) => Unwrapped(instance) switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation { Instance: null or IInstanceReferenceOperation } field => field.Field,
            IPropertyReferenceOperation { Instance: null or IInstanceReferenceOperation } property => property.Property,
            _ => null,
        };

        private static IOperation? Unwrapped(IOperation? operation)
        {
            while (operation is IConversionOperation or IParenthesizedOperation)
                operation = operation is IConversionOperation conversion ? conversion.Operand : ((IParenthesizedOperation)operation).Operand;
            return operation;
        }
    }
}
