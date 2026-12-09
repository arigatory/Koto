using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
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
/// A code is the argument for a constructor parameter named <c>code</c> of <c>Koto.Domain.Error</c> or of a record
/// deriving from it, when the compiler knows its value.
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

    // Last segments that say "there is no such thing" in other words.
    private static readonly string[] NotFoundWords = ["missing", "unknown", "does-not-exist", "not-exists", "no-such", "absent", "not-found"];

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
            start.RegisterOperationAction(c => Check(c, ((IInvocationOperation)c.Operation).TargetMethod, ((IInvocationOperation)c.Operation).Arguments, error), OperationKind.Invocation);
            start.RegisterOperationAction(c => Check(c, ((IObjectCreationOperation)c.Operation).Constructor, ((IObjectCreationOperation)c.Operation).Arguments, error), OperationKind.ObjectCreation);
        });
    }

    private static void Check(OperationAnalysisContext context, IMethodSymbol? method, ImmutableArray<IArgumentOperation> arguments, INamedTypeSymbol error)
    {
        if (method is not { MethodKind: MethodKind.Constructor } || !IsError(method.ContainingType, error)) return;

        foreach (var argument in arguments)
        {
            if (argument.Parameter is null || !string.Equals(argument.Parameter.Name, "code", StringComparison.OrdinalIgnoreCase)) continue;
            if (!argument.Value.ConstantValue.HasValue || argument.Value.ConstantValue.Value is not string code) continue;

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

        foreach (var word in NotFoundWords)
        {
            if (last == word || last.StartsWith(word + "-", StringComparison.Ordinal) || last.EndsWith("-" + word, StringComparison.Ordinal))
                return code.Substring(0, lastDot) + ".not-found";
        }

        return null;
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
