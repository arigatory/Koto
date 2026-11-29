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
/// <item><description><b>KOTO001</b> — a result is discarded: <c>order.Cancel(reason, now);</c> as a statement.</description></item>
/// <item><description><b>KOTO002</b> — <c>FirstError</c> is returned as the failure: <c>return order.FirstError;</c> loses the other errors.</description></item>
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

    private static readonly DiagnosticDescriptor DiscardedResult = new(
        DiscardedResultId,
        title: "A result is discarded",
        messageFormat: "The result of '{0}' is discarded, so a refusal would go unnoticed. " +
                       "Return it, check it, or write '_ = …' to discard it on purpose.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "An operation that returns a result says 'no' by returning errors, not by throwing. " +
                     "When nobody looks at the result, the refusal disappears and the code goes on as if the operation had worked.",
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
        ImmutableArray.Create(DiscardedResult, FirstErrorReturned);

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
            start.RegisterOperationAction(c => CheckReturn(c, resultBase), OperationKind.Return);
        });
    }

    // order.Cancel(reason, now);   await handler.HandleAsync(command);   — and the same call left without await.
    private static void CheckStatement(OperationAnalysisContext context, INamedTypeSymbol resultBase)
    {
        var expression = WithoutConversions(((IExpressionStatementOperation)context.Operation).Operation);
        if (expression is null || !IsResult(expression.Type, resultBase)) return;

        // Only a call drops what a method returned: `_ = x`, `x = y` and `new T()` are not calls.
        var value = expression is IAwaitOperation awaited ? WithoutConversions(awaited.Operation) : expression;
        if (value is not IInvocationOperation call) return;

        if (call.TargetMethod.Name == "ConfigureAwait" && WithoutConversions(call.Instance) is IInvocationOperation configured)
            call = configured;
        if (VerifiesACallOnASubstitute(call)) return;

        context.ReportDiagnostic(Diagnostic.Create(DiscardedResult, expression.Syntax.GetLocation(), call.TargetMethod.Name));
    }

    // return x.FirstError;   return x.FirstError.ForField("email");   — in a method that answers with a result.
    private static void CheckReturn(OperationAnalysisContext context, INamedTypeSymbol resultBase)
    {
        var returned = ((IReturnOperation)context.Operation).ReturnedValue;
        if (returned is null || !IsResult(returned.Type, resultBase)) return;

        var value = WithoutConversions(returned);
        if (value is IInvocationOperation call) value = WithoutConversions(Receiver(call));

        if (value is not IPropertyReferenceOperation { Property.Name: "FirstError" } firstError) return;
        if (!IsResult(firstError.Property.ContainingType, resultBase)) return;

        var owner = firstError.Instance?.Syntax.ToString() ?? firstError.Property.ContainingType.Name;
        context.ReportDiagnostic(Diagnostic.Create(FirstErrorReturned, firstError.Syntax.GetLocation(), owner));
    }

    private static bool IsResult(ITypeSymbol? type, INamedTypeSymbol resultBase)
    {
        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1, Name: "Task" or "ValueTask" } task
            && task.ContainingNamespace.ToDisplayString() == "System.Threading.Tasks")
        {
            type = task.TypeArguments[0];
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
