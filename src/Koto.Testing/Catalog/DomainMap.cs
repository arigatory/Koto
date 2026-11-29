using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Koto.Application;
using Koto.Domain;

namespace Koto.Testing.Catalog;

/// <summary>
/// Writes the map of a domain straight from its code: aggregates with their operations and the numbers
/// their rules use, value objects, events, the error catalog and the use cases. One file an agent or a
/// newcomer reads instead of every source file — and it cannot drift, because a test regenerates it:
/// <code>
/// [Fact]
/// public void The_domain_map_is_up_to_date() =>
///     DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly]);
/// </code>
/// Summaries are quoted from the XML documentation when the project generates it
/// (<c>&lt;GenerateDocumentationFile&gt;true&lt;/GenerateDocumentationFile&gt;</c>).
/// </summary>
public static class DomainMap
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    /// <summary>Describes the domain found in <paramref name="assemblies"/> as Markdown.</summary>
    public static string Describe(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        var types = assemblies
            .SelectMany(AssemblyScanning.GetLoadableTypes)
            .Where(type => type is { IsAbstract: false, IsInterface: false, IsNested: false } && !IsCompilerGenerated(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .ToArray();
        var docs = new Summaries(assemblies);
        var map = new StringBuilder();

        map.Append("# Domain map\n\n");
        map.Append("Generated from the code by `DomainMap` (Koto.Testing). Do not edit it: change the code and run the tests.\n");

        WriteAggregates(map, types.Where(IsAggregate), docs);
        WriteValueObjects(map, types.Where(type => !IsAggregate(type) && IsValueObject(type)), docs);
        WriteEvents(map, types.Where(type => typeof(IDomainEvent).IsAssignableFrom(type)), docs);
        WriteErrors(map, assemblies);
        WriteUseCases(map, "Commands", types.Where(type => typeof(ICommandBase).IsAssignableFrom(type)), docs);
        WriteUseCases(map, "Queries", types.Where(type => typeof(IQueryBase).IsAssignableFrom(type)), docs);

        return map.ToString();
    }

    /// <summary>
    /// Asserts that the file at <paramref name="path"/> (relative to the calling test file) equals
    /// <see cref="Describe"/> for <paramref name="assemblies"/>. When it does not, the file is rewritten and
    /// the test fails once, so the change shows up in the diff next to the code that caused it.
    /// </summary>
    /// <param name="path">Where the map lives, relative to the test file, e.g. <c>"../docs/domain-map.md"</c>.</param>
    /// <param name="assemblies">The assemblies that hold the domain model and the use cases.</param>
    /// <param name="testFile">Filled in by the compiler.</param>
    /// <exception cref="InvalidOperationException">The file was missing or out of date; it has been rewritten.</exception>
    public static void ShouldBeUpToDate(string path, IEnumerable<Assembly> assemblies, [CallerFilePath] string testFile = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(assemblies);

        var file = Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(DirectoryOf(testFile), path));
        var expected = Describe([.. assemblies]);
        var actual = File.Exists(file) ? File.ReadAllText(file).ReplaceLineEndings("\n") : null;
        if (actual == expected)
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, expected);
        throw new InvalidOperationException(
            $"The domain map '{file}' was {(actual is null ? "missing" : "out of date")} and has been rewritten from the code. " +
            "Review the change and commit the file; the test passes on the next run.");
    }

    /// <summary>
    /// The directory of the calling test file. A deterministic build (<c>ContinuousIntegrationBuild=true</c>)
    /// compiles a mapped path such as <c>/_/tests/Shop.Tests/ArchitectureTests.cs</c> into
    /// <c>[CallerFilePath]</c>; the real file is then found by its trailing segments above the test binaries.
    /// </summary>
    private static string DirectoryOf(string testFile)
    {
        if (File.Exists(testFile))
            return Path.GetDirectoryName(testFile)!;

        var segments = testFile.Split('/', '\\').Where(segment => segment.Length > 0).ToArray();
        for (var root = new DirectoryInfo(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            for (var skip = 0; skip < segments.Length; skip++)
            {
                var candidate = Path.Combine([root.FullName, .. segments[skip..]]);
                if (File.Exists(candidate))
                    return Path.GetDirectoryName(candidate)!;
            }
        }

        throw new InvalidOperationException(
            $"Cannot find the test file '{testFile}' on disk, so a relative path has nothing to be relative to. " +
            "Pass an absolute path to DomainMap.ShouldBeUpToDate.");
    }

    // ── Sections ───────────────────────────────────────────────────────────────

    private static void WriteAggregates(StringBuilder map, IEnumerable<Type> aggregates, Summaries docs)
    {
        var any = false;
        foreach (var aggregate in aggregates)
        {
            if (!any)
                map.Append("\n## Aggregates\n");
            any = true;

            map.Append($"\n### {aggregate.Name}\n\n");
            if (docs.Of(aggregate) is { } summary)
                map.Append(summary).Append("\n\n");
            if (IsEventSourced(aggregate))
                map.Append("Event-sourced: its state is rebuilt from its events.\n\n");

            var numbers = RuleNumbers(aggregate, docs).ToArray();
            if (numbers.Length > 0)
            {
                map.Append("Rules in numbers:\n\n");
                foreach (var line in numbers)
                    map.Append("- ").Append(line).Append('\n');
                map.Append('\n');
            }

            map.Append("Operations:\n\n");
            foreach (var operation in Operations(aggregate))
                map.Append($"- `{Signature(operation)}` → `{Returns(operation)}`\n");
        }
    }

    private static void WriteValueObjects(StringBuilder map, IEnumerable<Type> valueObjects, Summaries docs)
    {
        var any = false;
        foreach (var valueObject in valueObjects)
        {
            if (!any)
                map.Append("\n## Value objects\n\n");
            any = true;

            map.Append($"- `{valueObject.Name}`");
            if (docs.Of(valueObject) is { } summary)
                map.Append(" — ").Append(summary);
            map.Append('\n');
            foreach (var factory in Factories(valueObject))
                map.Append($"  - `{Signature(factory)}` → `{Returns(factory)}`\n");
            foreach (var number in RuleNumbers(valueObject, docs))
                map.Append("  - ").Append(number).Append('\n');
        }
    }

    private static void WriteEvents(StringBuilder map, IEnumerable<Type> events, Summaries docs)
    {
        var any = false;
        foreach (var @event in events)
        {
            if (!any)
                map.Append("\n## Domain events\n\n");
            any = true;
            map.Append($"- `{@event.Name}({Data(@event)})`");
            if (docs.Of(@event) is { } summary)
                map.Append(" — ").Append(summary);
            map.Append('\n');
        }
    }

    private static void WriteErrors(StringBuilder map, Assembly[] assemblies)
    {
        var entries = ErrorCatalog.Scan(assemblies).OrderBy(entry => entry.Code, StringComparer.Ordinal).ToArray();
        if (entries.Length == 0)
            return;

        map.Append("\n## Errors\n\n");
        map.Append("| Code | Error | Details |\n|---|---|---|\n");
        foreach (var entry in entries)
        {
            var details = entry.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => entry.DetailKeys.Contains(CamelCase(property.Name)))
                .OrderBy(property => property.MetadataToken)
                .Select(property => $"`{CamelCase(property.Name)}`: {Name(Unwrapped(property.PropertyType))}");
            map.Append($"| `{entry.Code}` | `{entry.Type.Name}` | {string.Join(", ", details)} |\n");
        }
    }

    private static void WriteUseCases(StringBuilder map, string title, IEnumerable<Type> requests, Summaries docs)
    {
        var any = false;
        foreach (var request in requests)
        {
            if (!any)
                map.Append($"\n## {title}\n\n");
            any = true;

            map.Append($"- `{request.Name}({Data(request)})`");
            if (ResultOf(request) is { } result)
                map.Append($" → `{Name(result)}`");
            if (docs.Of(request) is { } summary)
                map.Append(" — ").Append(summary);
            map.Append('\n');
        }
    }

    // ── What counts as what ────────────────────────────────────────────────────

    private static bool IsAggregate(Type type) =>
        DerivesFrom(type, typeof(AggregateRoot<>)) || IsEventSourced(type);

    private static bool IsEventSourced(Type type) => DerivesFrom(type, typeof(EventSourcedAggregateRoot<>));

    // A value object either derives from ValueObject or is built only through a factory that can refuse.
    private static bool IsValueObject(Type type) =>
        typeof(ValueObject).IsAssignableFrom(type)
        || (!DerivesFrom(type, typeof(Entity<>)) && !typeof(Error).IsAssignableFrom(type) && Factories(type).Any());

    private static IEnumerable<MethodInfo> Factories(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(Result<>).MakeGenericType(type))
            .OrderBy(method => method.MetadataToken);

    private static IEnumerable<MethodInfo> Operations(Type type) =>
        type.GetMethods(Declared)
            .Where(method => !method.IsSpecialName && !IsCompilerGenerated(method)
                             && method.GetBaseDefinition().DeclaringType == type)
            .OrderBy(method => method.MetadataToken);

    private static IEnumerable<string> RuleNumbers(Type type, Summaries docs)
    {
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Where(field => field.IsLiteral || field.IsInitOnly)
                     .OrderBy(field => field.MetadataToken))
        {
            var value = Convert.ToString(field.GetValue(null), System.Globalization.CultureInfo.InvariantCulture);
            var line = $"`{field.Name}` = {value}";
            yield return docs.Of(field) is { } summary ? $"{line} — {summary}" : line;
        }
    }

    private static Type? ResultOf(Type request) =>
        request.GetInterfaces()
            .Where(contract => contract.IsGenericType
                               && (contract.GetGenericTypeDefinition() == typeof(ICommand<>)
                                   || contract.GetGenericTypeDefinition() == typeof(IQuery<>)))
            .Select(contract => contract.GetGenericArguments()[0])
            .FirstOrDefault();

    private static bool DerivesFrom(Type type, Type openGenericBase)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == openGenericBase)
                return true;
        }

        return false;
    }

    private static bool IsCompilerGenerated(MemberInfo member) =>
        member.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) || member.Name.Contains('<', StringComparison.Ordinal);

    // ── Rendering ──────────────────────────────────────────────────────────────

    private static string Signature(MethodInfo method) =>
        $"{method.Name}({string.Join(", ", method.GetParameters().Select(parameter => $"{Name(Nullability.Create(parameter))} {parameter.Name}"))})";

    private static string Returns(MethodInfo method) => Name(Nullability.Create(method.ReturnParameter));

    // Nullable reference types are not part of System.Type; they are read from the compiler's annotations.
    private static NullabilityInfoContext Nullability => new();

    private static string Name(NullabilityInfo info)
    {
        if (info.ElementType is { } element)
            return Name(element) + "[]";
        if (Nullable.GetUnderlyingType(info.Type) is { } underlying)
            return Name(underlying) + "?";

        var name = info.GenericTypeArguments.Length > 0 && info.Type.IsGenericType
            ? $"{info.Type.Name[..info.Type.Name.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", info.GenericTypeArguments.Select(Name))}>"
            : Name(info.Type);
        return info.ReadState == NullabilityState.Nullable && !info.Type.IsValueType ? name + "?" : name;
    }

    // The data a record carries: its own public properties, in declaration order.
    private static string Data(Type type) =>
        string.Join(", ", type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(property => property.Name != "EqualityContract")
            .OrderBy(property => property.MetadataToken)
            .Select(property => $"{Name(Nullability.Create(property))} {property.Name}"));

    private static Type Unwrapped(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(StronglyTypedId<>))
                return current.GetGenericArguments()[0];
        }

        return type;
    }

    private static string CamelCase(string name) => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(name);

    private static string Name(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return Name(underlying) + "?";
        if (type.IsArray)
            return Name(type.GetElementType()!) + "[]";
        if (type.IsGenericType)
        {
            var name = type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)];
            return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>";
        }

        return Type.GetTypeCode(type) switch
        {
            _ when type == typeof(void) => "void",
            _ when type == typeof(object) => "object",
            _ when type.IsEnum => type.Name,
            TypeCode.String => "string",
            TypeCode.Boolean => "bool",
            TypeCode.Int32 => "int",
            TypeCode.Int64 => "long",
            TypeCode.Decimal => "decimal",
            TypeCode.Double => "double",
            _ => type.Name,
        };
    }

    /// <summary>The <c>&lt;summary&gt;</c> texts of the XML documentation files that sit next to the assemblies.</summary>
    private sealed class Summaries
    {
        private readonly Dictionary<string, string> _byMember = new(StringComparer.Ordinal);

        public Summaries(IEnumerable<Assembly> assemblies)
        {
            foreach (var assembly in assemblies)
            {
                var file = Path.ChangeExtension(assembly.Location, ".xml");
                if (string.IsNullOrEmpty(assembly.Location) || !File.Exists(file))
                    continue;

                foreach (var member in XDocument.Load(file).Descendants("member"))
                {
                    var name = member.Attribute("name")?.Value;
                    var summary = member.Element("summary");
                    if (name is not null && summary is not null)
                        _byMember[name] = Plain(summary);
                }
            }
        }

        public string? Of(Type type) => _byMember.GetValueOrDefault("T:" + type.FullName);

        public string? Of(FieldInfo field) => _byMember.GetValueOrDefault($"F:{field.DeclaringType!.FullName}.{field.Name}");

        // <see cref="T:Shop.Domain.Orders.Order"/> reads as "Order"; whitespace collapses to single spaces.
        private static string Plain(XElement summary)
        {
            var text = new StringBuilder();
            foreach (var node in summary.Nodes())
            {
                text.Append(node switch
                {
                    XText plain => plain.Value,
                    XElement reference when reference.Attribute("cref")?.Value is { } cref => cref[(cref.LastIndexOf('.') + 1)..],
                    XElement other => other.Value,
                    _ => "",
                });
            }

            return string.Join(' ', text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
    }
}
