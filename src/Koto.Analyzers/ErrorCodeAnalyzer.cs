using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Koto.Analyzers;

/// <summary>
/// Checks an error code where it is written instead of where the error is first built — usually the rare path
/// of a refusal, where a bad code turns the answer into a 500.
/// <list type="bullet">
/// <item><description><b>KOTO003</b> — a constant code does not match the format: <c>: Error("Shop.OrderNotFound", …)</c>.</description></item>
/// <item><description><b>KOTO004</b> — a code reads like "not found" but does not end in <c>.not-found</c>, so it answers 422, not 404.</description></item>
/// </list>
/// A code is a constant argument that reaches the <c>code</c> parameter of <c>Koto.Domain.Error</c>: given to it
/// directly (<c>: Error("…", …)</c>) or handed on by the constructors of a record deriving from it
/// (<c>new Custom("…")</c> where <c>Custom(string code) : base(code, …)</c>). A parameter that only goes into the
/// message — a provider's own code — is not an error code.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ErrorCodeAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Id of "the error code does not match the format".</summary>
    public const string InvalidCodeId = "KOTO003";

    /// <summary>Id of "the code reads like not found but answers 422".</summary>
    public const string NotFoundLookAlikeId = "KOTO004";

    private const string Category = "Koto";
    private const string HelpLink = "https://github.com/arigatory/Koto/blob/main/src/Koto.Domain/README.md#analyzers";

    /// <summary>
    /// The format of a code: kebab-case segments, at least three, separated by dots. The same as
    /// <c>Koto.Domain.ErrorCode.Pattern</c> (the analyzer cannot reference Koto.Domain; a test keeps the two equal).
    /// </summary>
    public const string Pattern = @"^[a-z0-9]+(?:-[a-z0-9]+)*(?:\.[a-z0-9]+(?:-[a-z0-9]+)*){2,}$";

    private static readonly Regex Format = new(Pattern, RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    // Last segments that say "there is no such thing" in other words. Only the whole segment counts
    // ("shop.order.missing"); a segment that names what is missing ("missing-postcode", "unknown-currency") is a
    // refusal about a part of the request.
    private static readonly string[] NotFoundWords = ["missing", "unknown", "does-not-exist", "not-exists", "no-such", "absent"];

    // Endings that say "not found" about the thing the segment names: "order-not-found", "order-does-not-exist".
    private static readonly string[] NotFoundEndings = ["-not-found", "-does-not-exist", "-not-exists"];

    private const string InvalidCodeDescription =
        "Error checks its code when it is built, which is usually the rare moment a rule refuses: " +
        "a bad code then answers 500 instead of the refusal.";

    private static readonly DiagnosticDescriptor InvalidCode = new(
        InvalidCodeId,
        title: "An error code does not match the format",
        messageFormat: "Error code '{0}' must have at least three kebab-case segments separated by dots " +
                       "(context.entity.problem), so building this error would throw. For example 'orders.order.not-found'.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: InvalidCodeDescription,
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor InvalidCodeWithSuggestion = new(
        InvalidCodeId,
        title: "An error code does not match the format",
        messageFormat: "Error code '{0}' must have at least three kebab-case segments separated by dots " +
                       "(context.entity.problem), so building this error would throw. Write '{1}' instead.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: InvalidCodeDescription,
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor NotFoundLookAlike = new(
        NotFoundLookAlikeId,
        title: "An error code reads like 'not found' but answers 422",
        messageFormat: "Error code '{0}' reads like 'not found', but only a code that ends in '.not-found' answers 404; " +
                       "this one answers 422. Write '{1}'.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The HTTP status of an error is derived from its code: '.not-found' is 404, '.already-' is 409, " +
                     "the rest of the domain errors 422.",
        helpLinkUri: HelpLink);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(InvalidCode, InvalidCodeWithSuggestion, NotFoundLookAlike);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            var error = start.Compilation.GetTypeByMetadataName("Koto.Domain.Error");
            if (error is null) return;

            // `: Error("…", …)` and `: base("…", …)` are invocations of a constructor; `new X("…")` is an object creation.
            var flows = new CodeFlows(error, start.Compilation);
            start.RegisterOperationAction(c => Check(c, ((IInvocationOperation)c.Operation).TargetMethod, ((IInvocationOperation)c.Operation).Arguments, flows), OperationKind.Invocation);
            start.RegisterOperationAction(c => Check(c, ((IObjectCreationOperation)c.Operation).Constructor, ((IObjectCreationOperation)c.Operation).Arguments, flows), OperationKind.ObjectCreation);
        });
    }

    private static void Check(OperationAnalysisContext context, IMethodSymbol? method, ImmutableArray<IArgumentOperation> arguments, CodeFlows flows)
    {
        if (method is not { MethodKind: MethodKind.Constructor } || !IsError(method.ContainingType, flows.Error)) return;

        foreach (var argument in arguments)
        {
            if (argument.Parameter is null || !argument.Value.ConstantValue.HasValue || argument.Value.ConstantValue.Value is not string code) continue;
            if (!flows.ReachesCode(method, argument.Parameter.Ordinal, context.Operation.SemanticModel)) continue;

            var location = argument.Value.Syntax.GetLocation();
            if (!Format.IsMatch(code))
            {
                context.ReportDiagnostic(Suggest(code) is { } suggestion
                    ? Diagnostic.Create(InvalidCodeWithSuggestion, location, code, suggestion)
                    : Diagnostic.Create(InvalidCode, location, code));
            }
            else if (ReadsLikeNotFound(code) is { } better)
            {
                context.ReportDiagnostic(Diagnostic.Create(NotFoundLookAlike, location, code, better));
            }
        }
    }

    // Which constructor parameters end up as the code of Koto.Domain.Error. Each constructor is read once per compilation.
    private sealed class CodeFlows(INamedTypeSymbol error, Compilation compilation)
    {
        private readonly ConcurrentDictionary<(IMethodSymbol Constructor, int Ordinal), bool> _known = new(new ParameterComparer());

        public INamedTypeSymbol Error { get; } = error;

        public bool ReachesCode(IMethodSymbol constructor, int ordinal, SemanticModel? model) =>
            ReachesCode(constructor, ordinal, model, depth: 0);

        // Does the parameter at `ordinal` of `constructor` end up as the code of Koto.Domain.Error?
        private bool ReachesCode(IMethodSymbol constructor, int ordinal, SemanticModel? model, int depth)
        {
            var parameter = constructor.Parameters[ordinal];
            if (SymbolEqualityComparer.Default.Equals(constructor.ContainingType, Error))
                return string.Equals(parameter.Name, "code", StringComparison.OrdinalIgnoreCase);
            if (depth > 8)
                return false;
            if (_known.TryGetValue((constructor, ordinal), out var known))
                return known;

            var reaches = Follow(constructor, parameter, model, depth);
            _known[(constructor, ordinal)] = reaches;
            return reaches;
        }

        private bool Follow(IMethodSymbol constructor, IParameterSymbol parameter, SemanticModel? model, int depth)
        {
            // The constructor's call of the next one: `: base(…)`, `: this(…)`, or the base list of a primary constructor.
            var call = constructor.DeclaringSyntaxReferences
                .Select(reference => reference.GetSyntax())
                .Select(syntax => syntax switch
                {
                    ConstructorDeclarationSyntax { Initializer: { } initializer } => (SyntaxNode)initializer,
                    TypeDeclarationSyntax { ParameterList: not null, BaseList.Types: { Count: > 0 } types }
                        when types[0] is PrimaryConstructorBaseTypeSyntax primary => primary,
                    _ => null,
                })
                .FirstOrDefault(syntax => syntax is not null);
            if (call is null)
            {
                // Compiled elsewhere (a referenced assembly), so its body cannot be read: trust the parameter's name.
                return constructor.DeclaringSyntaxReferences.IsEmpty && string.Equals(parameter.Name, "code", StringComparison.OrdinalIgnoreCase);
            }

            var callModel = model is not null && model.SyntaxTree == call.SyntaxTree ? model : SemanticModelOf(call.SyntaxTree);
            if (callModel.GetOperation(call) is not IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Constructor } next } invocation)
                return false;

            foreach (var argument in invocation.Arguments)
            {
                var value = argument.Value;
                while (value is IConversionOperation conversion)
                    value = conversion.Operand;
                if (value is IParameterReferenceOperation reference
                    && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter)
                    && argument.Parameter is not null
                    && ReachesCode(next, argument.Parameter.Ordinal, callModel, depth + 1))
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class ParameterComparer : IEqualityComparer<(IMethodSymbol Constructor, int Ordinal)>
        {
            public bool Equals((IMethodSymbol Constructor, int Ordinal) x, (IMethodSymbol Constructor, int Ordinal) y) =>
                x.Ordinal == y.Ordinal && SymbolEqualityComparer.Default.Equals(x.Constructor, y.Constructor);

            public int GetHashCode((IMethodSymbol Constructor, int Ordinal) key) =>
                (SymbolEqualityComparer.Default.GetHashCode(key.Constructor) * 31) + key.Ordinal;
        }

        // A constructor declared in another file: its call of the base is read from that file. The analysis gets a
        // model only for the file it is in; the result is kept per constructor, so each one is read once.
#pragma warning disable RS1030 // No other API reaches the body of a constructor declared in another file.
        private SemanticModel SemanticModelOf(SyntaxTree tree) => compilation.GetSemanticModel(tree);
#pragma warning restore RS1030
    }

    private static bool IsError(INamedTypeSymbol? type, INamedTypeSymbol error)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(type, error)) return true;
        }

        return false;
    }

    // "shop.order.missing" → "shop.order.not-found"; null when the code says something else.
    private static string? ReadsLikeNotFound(string code)
    {
        var lastDot = code.LastIndexOf('.');
        var last = code.Substring(lastDot + 1);
        if (last == "not-found") return null;

        return NotFoundWords.Contains(last) || NotFoundEndings.Any(ending => last.EndsWith(ending, StringComparison.Ordinal))
            ? code.Substring(0, lastDot) + ".not-found"
            : null;
    }

    // Kebab-case every segment; while there are fewer than three, split the last hyphenated segment at its
    // first hyphen: "Shop.OrderNotFound" → "shop.order-not-found" → "shop.order.not-found".
    private static string? Suggest(string code)
    {
        var segments = code.Split('.').Select(Kebab).Where(segment => segment.Length > 0).ToList();
        while (segments.Count < 3)
        {
            var index = segments.FindLastIndex(segment => segment.Contains('-'));
            if (index < 0) break;
            var segment = segments[index];
            var hyphen = segment.IndexOf('-');
            segments[index] = segment.Substring(0, hyphen);
            segments.Insert(index + 1, segment.Substring(hyphen + 1));
        }

        var suggestion = string.Join(".", segments);
        return Format.IsMatch(suggestion) ? suggestion : null;
    }

    private static string Kebab(string segment)
    {
        var text = new StringBuilder();
        for (var i = 0; i < segment.Length; i++)
        {
            var c = segment[i];
            if (char.IsUpper(c) && i > 0 && char.IsLetterOrDigit(segment[i - 1]) && !char.IsUpper(segment[i - 1]))
                text.Append('-');
            text.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');
        }

        return string.Join("-", text.ToString().Split(['-'], StringSplitOptions.RemoveEmptyEntries));
    }
}
