using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Koto.Analyzers;

/// <summary>
/// An outcome of a command (<c>Koto.Domain.Outcome</c>) never reaches the client as it is: the endpoint answers it.
/// <list type="bullet">
/// <item><description><b>KOTO009</b> — an answer leaves an outcome out: <c>Answer</c> of
/// <c>CommandEndpoint&lt;TCommand, TOutcome, TResult&gt;</c> / <c>MappedCommandEndpoint&lt;TRequest, TCommand, TOutcome,
/// TResult&gt;</c>, a lambda passed as the <c>answer:</c> of <c>ToHttpResult(Async)</c> / <c>ToActionResult(Async)</c>, or a
/// method shaped like an answer (one parameter of an abstract outcome, an <c>AppResult&lt;T&gt;</c> back), does not name a
/// concrete outcome in a type pattern (<c>X x =&gt;</c>, <c>case X</c>, <c>is X</c>; an abstract type between it and
/// <c>TOutcome</c> names its outcomes too). <c>_</c> and <c>default</c> do not count. The outcomes are the concrete types
/// derived from <c>TOutcome</c> in its assembly, so the same rule asks every concrete outcome to be <c>sealed</c> and to
/// live in the assembly of its base.</description></item>
/// <item><description><b>KOTO010</b> — an outcome is sent as the answer: <c>CommandEndpoint&lt;TCommand, TResult&gt;</c> or
/// <c>MappedCommandEndpoint&lt;TRequest, TCommand, TResult&gt;</c> with an outcome for <c>TResult</c>, or
/// <c>ToHttpResult(Async)</c> / <c>ToActionResult(Async)</c> without <c>answer:</c> on an outcome.</description></item>
/// </list>
/// The endpoint types are known by name: the analyzer needs no reference to FastEndpoints or ASP.NET Core.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OutcomeAnswerAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Id of "An outcome is not answered".</summary>
    public const string UnansweredId = "KOTO009";

    /// <summary>Id of "An outcome is not an answer".</summary>
    public const string NotAnAnswerId = "KOTO010";

    private const string Category = "Koto";
    private const string HelpLink = "https://github.com/arigatory/Koto/blob/main/src/Koto.Domain/README.md#analyzers";
    private const string Endpoints = "Koto.Api.FastEndpoints.Endpoints";
    private const string AspNetCore = "Koto.Api.AspNetCore";

    private static readonly string[] Mappers = ["ToHttpResult", "ToHttpResultAsync", "ToActionResult", "ToActionResultAsync"];

    private static readonly DiagnosticDescriptor Unanswered = new(
        UnansweredId,
        "An outcome is not answered",
        messageFormat: "'{0}' does not answer '{1}': the command commits it and the client would get 500. " +
                       "Name it in a pattern ('{1} … =>'); '_' and 'default' do not count.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A command with an outcome commits every ending of it; what the client hears is the answer. An outcome " +
                     "the answer forgot reaches it only after the commit, as an exception.",
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor OpenOutcome = new(
        UnansweredId,
        "An outcome is not answered",
        messageFormat: "'{0}' is a concrete outcome: make it sealed, so that an answer can name every outcome",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The answer of an endpoint names each concrete outcome; a type derived from one would slip past it.",
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor ForeignOutcome = new(
        UnansweredId,
        "An outcome is not answered",
        messageFormat: "'{0}' derives from the outcome '{1}' of another assembly: declare it next to '{1}', where the " +
                       "answers look for the outcomes",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The outcomes of a command are the concrete types derived from its outcome in the assembly that declares it.",
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor NotAnAnswer = new(
        NotAnAnswerId,
        "An outcome is not an answer",
        messageFormat: "'{0}' would send the outcome '{1}' to the client as it is: an outcome is not an answer. {2}.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "An outcome is what the command reports to the service; the client gets the answer to it.",
        helpLinkUri: HelpLink);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(Unanswered, OpenOutcome, ForeignOutcome, NotAnAnswer);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var outcome = start.Compilation.GetTypeByMetadataName("Koto.Domain.Outcome");
            if (outcome is null) return;

            var outcomes = new ConcurrentDictionary<ITypeSymbol, ImmutableArray<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
            ImmutableArray<INamedTypeSymbol> OutcomesOf(ITypeSymbol type) => outcomes.GetOrAdd(type, t => ConcreteOutcomes(t));

            start.RegisterSymbolAction(c => CheckType(c, outcome), SymbolKind.NamedType);
            start.RegisterOperationBlockAction(c => CheckAnswerMethod(c, outcome, OutcomesOf));
            start.RegisterOperationAction(c => CheckMapper(c, outcome, OutcomesOf), OperationKind.Invocation);
        });
    }

    // ── Types: the shape of an outcome, and an endpoint of the old form ────────

    private static void CheckType(SymbolAnalysisContext context, INamedTypeSymbol outcome)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        var location = type.Locations.FirstOrDefault();
        if (location is null) return;

        if (DerivesFrom(type, outcome))
        {
            if (!type.IsAbstract && !type.IsSealed)
                context.ReportDiagnostic(Diagnostic.Create(OpenOutcome, location, type.Name));
            for (var current = type.BaseType; current is not null && !Same(current, outcome); current = current.BaseType)
            {
                if (!SymbolEqualityComparer.Default.Equals(current.ContainingAssembly, type.ContainingAssembly))
                {
                    context.ReportDiagnostic(Diagnostic.Create(ForeignOutcome, location, type.Name, current.Name));
                    break;
                }
            }
        }

        // CommandEndpoint<TCommand, TResult>, MappedCommandEndpoint<TRequest, TCommand, TResult> with an outcome for TResult.
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (!IsEndpoint(current, "CommandEndpoint", 2) && !IsEndpoint(current, "MappedCommandEndpoint", 3)) continue;
            var result = current.TypeArguments[current.TypeArguments.Length - 1];
            if (DerivesFrom(result, outcome) || Same(result, outcome))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    NotAnAnswer, location, type.Name, result.Name,
                    "Use CommandEndpoint<TCommand, TOutcome, TResult> (MappedCommandEndpoint<TRequest, TCommand, TOutcome, TResult>) and answer each outcome"));
            }

            break;
        }
    }

    // ── Answer of an endpoint with an outcome ──────────────────────────────────

    // Answer of CommandEndpoint<TCommand, TOutcome, TResult> / MappedCommandEndpoint<…, TOutcome, TResult>, and any method
    // shaped like an answer — one parameter of an abstract outcome, an AppResult<T> back — since that is what a mapper's
    // answer: takes as a method group.
    private static void CheckAnswerMethod(
        OperationBlockAnalysisContext context, INamedTypeSymbol outcome, Func<ITypeSymbol, ImmutableArray<INamedTypeSymbol>> outcomesOf)
    {
        if (context.OwningSymbol is not IMethodSymbol { Parameters.Length: 1, MethodKind: MethodKind.Ordinary } method) return;
        var answered = method.Parameters[0].Type;
        if (!DerivesFrom(answered, outcome) && !Same(answered, outcome)) return;
        if (!IsEndpointAnswer(method)
            && !(answered.IsAbstract && method.ReturnType is INamedTypeSymbol { Name: "AppResult", TypeArguments.Length: 1 } returned
                 && returned.ContainingNamespace?.ToDisplayString() == "Koto.Application"))
            return;

        var named = Named(context.OperationBlocks);
        var where = method.Locations.FirstOrDefault();
        foreach (var missing in Missing(answered, outcomesOf(answered), named))
            context.ReportDiagnostic(Diagnostic.Create(Unanswered, where, $"{method.ContainingType.Name}.{method.Name}", missing.Name));
    }

    private static bool IsEndpointAnswer(IMethodSymbol method)
    {
        if (method is not { Name: "Answer", IsOverride: true }) return false;
        var overridden = method.OverriddenMethod;
        while (overridden?.OverriddenMethod is not null)
            overridden = overridden.OverriddenMethod;
        return overridden?.ContainingType is { } declaring
               && (IsEndpoint(declaring, "CommandEndpoint", 3) || IsEndpoint(declaring, "MappedCommandEndpoint", 4));
    }

    // ── ToHttpResult / ToActionResult, with and without answer: ────────────────

    private static void CheckMapper(
        OperationAnalysisContext context, INamedTypeSymbol outcome, Func<ITypeSymbol, ImmutableArray<INamedTypeSymbol>> outcomesOf)
    {
        var call = (IInvocationOperation)context.Operation;
        var target = call.TargetMethod;
        if (!Mappers.Contains(target.Name) || target.ContainingNamespace?.ToDisplayString() != AspNetCore || !target.IsExtensionMethod)
            return;

        var answer = call.Arguments.FirstOrDefault(argument => argument.Parameter?.Name == "answer");
        if (answer is null)
        {
            if (ResultOf(target) is { } sent && (DerivesFrom(sent, outcome) || Same(sent, outcome)))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    NotAnAnswer, call.Syntax.GetLocation(), target.Name, sent.Name, "Pass answer: and answer each outcome"));
            }

            return;
        }

        if (target.TypeArguments.Length != 2) return;
        var answered = target.TypeArguments[0];
        var body = AnswerBody(answer.Value);
        if (body is null) return;   // a method group or a delegate held in a variable: checked where it is declared

        var named = Named([body]);
        foreach (var missing in Missing(answered, outcomesOf(answered), named))
            context.ReportDiagnostic(Diagnostic.Create(Unanswered, answer.Syntax.GetLocation(), target.Name, missing.Name));
    }

    // A lambda's body. A method group is checked where it is declared: it has the shape of an answer.
    private static IOperation? AnswerBody(IOperation value)
    {
        while (value is IConversionOperation conversion)
            value = conversion.Operand;
        return value is IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda } ? lambda.Body : null;
    }

    // The T of AppResult<T> or Task<AppResult<T>> a mapper takes.
    private static ITypeSymbol? ResultOf(IMethodSymbol mapper)
    {
        var received = mapper.Parameters.FirstOrDefault()?.Type as INamedTypeSymbol;
        if (received is { Name: "Task", TypeArguments.Length: 1 })
            received = received.TypeArguments[0] as INamedTypeSymbol;
        return received is { Name: "AppResult", TypeArguments.Length: 1 } ? received.TypeArguments[0] : null;
    }

    // ── What an answer names, and what it leaves out ───────────────────────────

    private static List<ITypeSymbol> Named(IEnumerable<IOperation> blocks)
    {
        var named = new List<ITypeSymbol>();
        foreach (var operation in blocks.SelectMany(block => block.DescendantsAndSelf()))
        {
            var type = operation switch
            {
                IDeclarationPatternOperation declaration => declaration.MatchedType,
                ITypePatternOperation pattern => pattern.MatchedType,
                IRecursivePatternOperation recursive => recursive.MatchedType,
                IIsTypeOperation isType => isType.TypeOperand,
                _ => null,
            };
            if (type is not null)
                named.Add(type);
        }

        return named;
    }

    // A concrete outcome is answered when a pattern names it, or names an abstract outcome between it and the base.
    private static IEnumerable<INamedTypeSymbol> Missing(ITypeSymbol answered, ImmutableArray<INamedTypeSymbol> outcomes, List<ITypeSymbol> named) =>
        outcomes.Where(concrete => !named.Any(type =>
            Same(type, concrete)
            || (type.IsAbstract && !Same(type, answered) && DerivesFrom(type, answered) && DerivesFrom(concrete, type))));

    // The concrete types derived from (or equal to) an outcome, in the assembly that declares it.
    private static ImmutableArray<INamedTypeSymbol> ConcreteOutcomes(ITypeSymbol answered)
    {
        var found = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
        if (answered.ContainingAssembly is not { } assembly) return found.ToImmutable();

        var pending = new Stack<INamespaceOrTypeSymbol>();
        pending.Push(assembly.GlobalNamespace);
        while (pending.Count > 0)
        {
            foreach (var member in pending.Pop().GetMembers())
            {
                if (member is INamespaceOrTypeSymbol container)
                    pending.Push(container);
                if (member is INamedTypeSymbol { IsAbstract: false, TypeKind: TypeKind.Class } type
                    && (Same(type, answered) || DerivesFrom(type, answered)))
                    found.Add(type);
            }
        }

        return found.OrderBy(type => type.Name, StringComparer.Ordinal).ToImmutableArray();
    }

    // ── Names ──────────────────────────────────────────────────────────────────

    private static bool IsEndpoint(INamedTypeSymbol type, string name, int arity) =>
        type.Name == name && type.Arity == arity && type.ContainingNamespace?.ToDisplayString() == Endpoints;

    private static bool DerivesFrom(ITypeSymbol type, ITypeSymbol @base)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (Same(current, @base)) return true;
        }

        return false;
    }

    private static bool Same(ITypeSymbol? left, ITypeSymbol? right) =>
        SymbolEqualityComparer.Default.Equals(left?.OriginalDefinition, right?.OriginalDefinition);
}
