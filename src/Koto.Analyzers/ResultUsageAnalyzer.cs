using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Koto.Analyzers;

/// <summary>
/// Keeps a refusal from getting lost on its way out. A "result" here is anything that implements
/// <c>Koto.Domain.IResultBase</c> — <c>Result</c>, <c>Result&lt;T&gt;</c>, <c>AppResult</c>, <c>AppResult&lt;T&gt;</c> —
/// directly or inside a <c>Task</c> / <c>ValueTask</c>.
/// <list type="bullet">
/// <item><description><b>KOTO001</b> — a result is discarded: <c>order.Cancel(reason, now);</c> as a statement
/// (also <c>order?.Cancel(…);</c>), or kept in a variable that nothing reads.</description></item>
/// <item><description><b>KOTO002</b> — <c>FirstError</c> becomes the failure: <c>return order.FirstError;</c>,
/// <c>Result.Failure(order.FirstError)</c>, or the same through a variable or a conditional — the other errors are lost.</description></item>
/// </list>
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ResultUsageAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Id of "a result is discarded".</summary>
    public const string DiscardedResultId = "KOTO001";

    /// <summary>Id of "FirstError is returned as the failure".</summary>
    public const string FirstErrorReturnedId = "KOTO002";

    private const string Category = "Koto";
    private const string HelpLink = "https://github.com/arigatory/Koto/blob/main/src/Koto.Domain/README.md#analyzers";

    private const string DiscardedDescription =
        "An operation that returns a result says 'no' by returning errors, not by throwing. " +
        "When nobody looks at the result, the refusal disappears and the code goes on as if the operation had worked.";

    private static readonly DiagnosticDescriptor DiscardedResult = new(
        DiscardedResultId,
        title: "A result is discarded",
        messageFormat: "The result of '{0}' is discarded, so a refusal would go unnoticed. " +
                       "Return it, check it, or write '_ = …' to discard it on purpose.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: DiscardedDescription,
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor StoredResult = new(
        DiscardedResultId,
        title: "A result is discarded",
        messageFormat: "The result of '{0}' is stored in '{1}', but nothing reads it, so a refusal would go unnoticed. " +
                       "Return it, check it, or write '_ = …' to discard it on purpose.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: DiscardedDescription,
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor FirstErrorReturned = new(
        FirstErrorReturnedId,
        title: "FirstError is returned as the failure",
        messageFormat: "'{0}.FirstError' passes on only the first error and loses the others. Return '{0}.Errors' instead.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A failed result can carry several errors. FirstError is the headline for a log or a test; " +
                     "Errors is what a caller should receive.",
        helpLinkUri: HelpLink);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(DiscardedResult, StoredResult, FirstErrorReturned);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            // No Koto.Domain in sight — nothing to check.
            var resultBase = start.Compilation.GetTypeByMetadataName("Koto.Domain.IResultBase");
            if (resultBase is null) return;

            start.RegisterOperationAction(c => CheckStatement(c, resultBase), OperationKind.ExpressionStatement);
            start.RegisterOperationBlockAction(c => CheckBlock(c, resultBase));
        });
    }

    // order.Cancel(reason, now);   await handler.HandleAsync(command);   order?.Cancel(reason, now);
    // — and the same call left without await, with or without ConfigureAwait.
    private static void CheckStatement(OperationAnalysisContext context, INamedTypeSymbol resultBase)
    {
        var expression = WithoutConversions(((IExpressionStatementOperation)context.Operation).Operation);
        if (expression is null || !IsResult(expression.Type, resultBase)) return;
        if (DroppedCall(expression) is not { } call || VerifiesACallOnASubstitute(call)) return;

        context.ReportDiagnostic(Diagnostic.Create(DiscardedResult, expression.Syntax.GetLocation(), call.TargetMethod.Name));
    }

    // Rules that need the whole method body: a result kept in a variable that nothing reads (KOTO001), and
    // FirstError that becomes a result — directly, through a call that wraps it, or through a variable (KOTO002).
    private static void CheckBlock(OperationBlockAnalysisContext context, INamedTypeSymbol resultBase)
    {
        var operations = context.OperationBlocks.SelectMany(block => block.DescendantsAndSelf()).ToList();

        // How each local is used: its initializer, whether it is assigned again, whether anything reads it.
        var initializers = new Dictionary<ILocalSymbol, IVariableDeclaratorOperation>(SymbolEqualityComparer.Default);
        var reassigned = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var read = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in operations)
        {
            if (operation is IVariableDeclaratorOperation { Initializer: not null } declarator)
                initializers[declarator.Symbol] = declarator;
            else if (operation is ILocalReferenceOperation local)
                (IsWrittenOnly(local) ? reassigned : read).Add(local.Local);
        }

        foreach (var declarator in initializers.Values)
        {
            if (read.Contains(declarator.Symbol)) continue;
            var value = WithoutConversions(declarator.Initializer!.Value);
            if (value is null || !IsResult(value.Type, resultBase)) continue;
            if (DroppedCall(value) is not { } call || VerifiesACallOnASubstitute(call)) continue;

            context.ReportDiagnostic(Diagnostic.Create(
                StoredResult, declarator.Syntax.GetLocation(), call.TargetMethod.Name, declarator.Symbol.Name));
        }

        foreach (var operation in operations)
        {
            var (firstError, at) = operation switch
            {
                // return x.FirstError;   AppResult a = x.FirstError;   cond ? x.FirstError : AppResult.Ok
                IConversionOperation conversion
                    when IsResult(conversion.Type, resultBase) && !IsResult(conversion.Operand.Type, resultBase)
                    => (FirstErrorIn(conversion.Operand), WithoutConversions(conversion.Operand)),
                // Result.Failure(x.FirstError);   AppResult.Failure(EnrichedError.From(x.FirstError))
                IInvocationOperation { TargetMethod: { IsStatic: true, Name: "Failure" } } failure
                    when IsResult(failure.TargetMethod.ContainingType, resultBase) && failure.Arguments.Length == 1
                    => (FirstErrorIn(failure.Arguments[0].Value), WithoutConversions(failure.Arguments[0].Value)),
                _ => (null, null),
            };
            if (firstError is null || !IsResult(firstError.Property.ContainingType, resultBase)) continue;

            // Point at the variable when the error travelled through one, otherwise at FirstError itself.
            var location = at is ILocalReferenceOperation ? at.Syntax.GetLocation() : firstError.Syntax.GetLocation();
            var owner = firstError.Instance?.Syntax.ToString() ?? firstError.Property.ContainingType.Name;
            context.ReportDiagnostic(Diagnostic.Create(FirstErrorReturned, location, owner));
        }

        // x.FirstError, x.FirstError.ForField("email"), EnrichedError.From(x.FirstError), or a variable that holds one.
        IPropertyReferenceOperation? FirstErrorIn(IOperation? operation)
        {
            for (var hops = 0; hops < 8; hops++)
            {
                switch (WithoutConversions(operation))
                {
                    case IPropertyReferenceOperation { Property.Name: "FirstError" } property:
                        return property;
                    case IInvocationOperation call when !IsResult(call.Type, resultBase):
                        operation = Receiver(call) ?? (call.Arguments.Length == 1 ? call.Arguments[0].Value : null);
                        break;
                    case ILocalReferenceOperation local
                        when !reassigned.Contains(local.Local) && initializers.TryGetValue(local.Local, out var declarator):
                        operation = declarator.Initializer!.Value;
                        break;
                    default:
                        return null;
                }
            }

            return null;
        }
    }

    // The call whose result an expression hands on: a call, an awaited call, a null-conditional call.
    // Only a call drops what a method returned: `_ = x`, `x = y` and `new T()` are not calls.
    private static IInvocationOperation? DroppedCall(IOperation expression)
    {
        var value = expression is IAwaitOperation awaited ? WithoutConversions(awaited.Operation) : expression;
        while (value is IConditionalAccessOperation conditional)
            value = WithoutConversions(conditional.WhenNotNull);
        if (value is not IInvocationOperation call) return null;

        if (call.TargetMethod.Name == "ConfigureAwait" && WithoutConversions(call.Instance) is IInvocationOperation configured)
            call = configured;
        return call;
    }

    // `x = …` writes x without reading it; `x += …`, `x++` and `ref x` read it as well.
    private static bool IsWrittenOnly(ILocalReferenceOperation local) =>
        local.Parent is ISimpleAssignmentOperation assignment && assignment.Target == local;

    private static bool IsResult(ITypeSymbol? type, INamedTypeSymbol resultBase)
    {
        // Task<Result>, ValueTask<Result>, and what ConfigureAwait makes of them.
        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } wrapper
            && ((wrapper.Name is "Task" or "ValueTask" && wrapper.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks")
                || (wrapper.Name is "ConfiguredTaskAwaitable" or "ConfiguredValueTaskAwaitable"
                    && wrapper.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices")))
        {
            type = wrapper.TypeArguments[0];
        }

        return type is not null
            && (SymbolEqualityComparer.Default.Equals(type, resultBase)
                || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, resultBase)));
    }

    // NSubstitute checks a call by repeating it: `await dispatcher.Received(1).SendAsync(command, ct);`.
    private static bool VerifiesACallOnASubstitute(IInvocationOperation call) =>
        WithoutConversions(Receiver(call)) is IInvocationOperation setup
        && setup.TargetMethod.ContainingAssembly?.Name == "NSubstitute";

    // The object a method is called on; for an extension method written as `x.Method()` that is its first argument.
    private static IOperation? Receiver(IInvocationOperation call) =>
        call.Instance
        ?? (call.TargetMethod.IsExtensionMethod && call.Arguments.Length > 0 ? call.Arguments[0].Value : null);

    private static IOperation? WithoutConversions(IOperation? operation)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;
        return operation;
    }
}
