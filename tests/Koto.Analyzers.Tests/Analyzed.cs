using Koto.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Koto.Analyzers.Tests;

/// <summary>What the analyzer reported: the rule, the piece of code it points at, and the message.</summary>
public sealed record Found(string Id, string Code, string Message, DiagnosticSeverity Severity);

/// <summary>Compiles a piece of C# against the Koto assemblies and runs the Koto analyzers over it.</summary>
internal static class Analyzed
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Koto.Application;
        using Koto.Domain;
        using NSubstitute;

        public sealed record Refused() : Error("test.order.refused", "Refused.");

        public sealed class Order
        {
            public Result Cancel() => Result.Ok;
            public Result<int> Count() => 1;
            public void Touch() { }
        }

        public interface IOrders
        {
            Task<AppResult> CancelAsync(Order order);
            Task<AppResult<int>> CountAsync();
            ValueTask<Result> CheckAsync();
        }

        """;

    // Everything the test process itself runs on: the base class library, Koto.Domain, Koto.Application, NSubstitute.
    private static readonly MetadataReference[] References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))];

    /// <summary>Analyzes <paramref name="members"/> as the members of a class, next to a small order model.</summary>
    public static Task<IReadOnlyList<Found>> Members(string members) =>
        Source(Prelude + "public class Sample\n{\n" + members + "\n}\n");

    /// <summary>Analyzes <paramref name="members"/> the way a test project would see them: with xUnit referenced.</summary>
    public static Task<IReadOnlyList<Found>> TestMembers(string members) =>
        Source(Prelude + "public class Sample\n{\n" + members + "\n}\n", asTests: true);

    /// <summary>Analyzes a whole source file.</summary>
    public static Task<IReadOnlyList<Found>> Source(string source, bool withKoto = true, bool asTests = false) =>
        Sources([source], withKoto, asTests);

    private static MetadataReference Library(string source, MetadataReference[] references)
    {
        var compilation = CSharpCompilation.Create(
            "Library",
            [CSharpSyntaxTree.ParseText(source, path: "Library.cs")],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success)
            throw new InvalidOperationException("The library does not compile:\n" + string.Join("\n", emitted.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }

    /// <summary>Analyzes several source files compiled together.</summary>
    public static async Task<IReadOnlyList<Found>> Sources(string[] sources, bool withKoto = true, bool asTests = false, string? library = null)
    {
        // The test process runs on xUnit; a sample is production code unless it asks to be a test project.
        var references = References
            .Where(r => withKoto || !Path.GetFileName(r.Display!).StartsWith("Koto.", StringComparison.Ordinal))
            .Where(r => asTests || !Path.GetFileName(r.Display!).StartsWith("xunit", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // Another assembly the sample references: a contract or a domain declared elsewhere.
        if (library is not null)
            references = [.. references, Library(library, references)];
        var compilation = CSharpCompilation.Create(
            "Sample",
            sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, path: $"File{index}.cs")),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var broken = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (broken.Count > 0)
            throw new InvalidOperationException("The sample does not compile:\n" + string.Join("\n", broken));

        var diagnostics = await compilation
            .WithAnalyzers([new ResultUsageAnalyzer(), new ErrorCodeAnalyzer(), new UncheckedValueAnalyzer(), new HandlerDependencyAnalyzer(), new OutcomeAnswerAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        return [.. diagnostics
            .OrderBy(d => d.Location.SourceTree!.FilePath, StringComparer.Ordinal)
            .ThenBy(d => d.Location.SourceSpan.Start)
            .Select(d => new Found(
                d.Id,
                d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan),
                d.GetMessage(),
                d.Severity))];
    }
}
