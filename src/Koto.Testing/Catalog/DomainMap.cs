using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml.Linq;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Inspection;
using static Koto.Testing.Inspection.Behavior;

namespace Koto.Testing.Catalog;

/// <summary>
/// Writes the map of a domain straight from its code: aggregates with their operations — what each one refuses
/// with and what it raises — and the numbers their rules use, value objects, events, the error catalog with the
/// HTTP status of every error, and the use cases with every answer they can give. One file an agent, a reviewer or
/// a newcomer reads instead of every source file — and it cannot drift, because a test regenerates it:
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

        var behavior = new Behavior(assemblies);
        var types = behavior.Types
            .Where(type => type is { IsAbstract: false, IsInterface: false, IsNested: false } && !IsCompilerGenerated(type))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .ToArray();
        var docs = new Summaries(assemblies);
        var map = new StringBuilder();

        map.Append("# Domain map\n\n");
        map.Append("Generated from the code by `DomainMap` (Koto.Testing). Do not edit it: change the code and run the tests.\n\n");
        map.Append("What an operation refuses with and raises, and what a use case may answer, is read from the compiled code; ");
        map.Append("calls through an interface (a repository, a service) are not followed. HTTP is the status Koto's API answers ");
        map.Append("by default (`KotoApiOptions`), read from the code alone: a field does not change it. ");
        map.Append("A command first answers its binding: a field it must carry and left out (a field bound from the route ");
        map.Append("answers in the route instead). `endpoint` is the endpoint of the command: its check before the command ");
        map.Append("and its answer to an outcome (a Minimal API or MVC answer is read when it is a method or a lambda of a class).\n");

        WriteAggregates(map, types.Where(IsAggregate), docs, behavior);
        WriteEntities(map, behavior.Entities, types.Where(IsAggregate).ToArray(), docs, behavior);
        WriteValueObjects(map, types.Where(type => !IsAggregate(type) && IsValueObject(type)), docs, behavior);
        WriteServices(map, behavior.Services, docs, behavior);
        WriteEvents(map, types.Where(type => typeof(IDomainEvent).IsAssignableFrom(type)), docs, behavior);
        WriteErrors(map, assemblies);
        WriteUseCases(map, "Commands", types.Where(type => typeof(ICommandBase).IsAssignableFrom(type)), docs, behavior);
        WriteUseCases(map, "Queries", types.Where(type => typeof(IQueryBase).IsAssignableFrom(type)), docs, behavior);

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

    private static void WriteAggregates(StringBuilder map, IEnumerable<Type> aggregates, Summaries docs, Behavior behavior)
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
                WriteOperation(map, operation, "", docs, behavior);
        }
    }

    // - `Cancel(string reason, DateTimeOffset now)` → `Result` — summary
    //   - refuses: `OrderAlreadyCancelled`, `CancellationWindowClosed`
    //   - raises: `OrderCancelledDomainEvent`
    private static void WriteOperation(StringBuilder map, MethodInfo operation, string indent, Summaries docs, Behavior behavior)
    {
        map.Append($"{indent}- `{Signature(operation)}` → `{Returns(operation)}`");
        if (docs.Of(operation) is { } summary)
            map.Append(" — ").Append(summary);
        map.Append('\n');

        var facts = behavior.Of(operation);
        if (facts.Refusals.Count > 0)
            map.Append($"{indent}  - refuses: {string.Join(", ", facts.Refusals.Select(error => $"`{error.Name}`"))}\n");
        if (facts.Events.Count > 0)
            map.Append($"{indent}  - raises: {string.Join(", ", facts.Events.Select(@event => $"`{@event.Name}`"))}\n");
    }

    private static void WriteValueObjects(StringBuilder map, IEnumerable<Type> valueObjects, Summaries docs, Behavior behavior)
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
                WriteOperation(map, factory, "  ", docs, behavior);
            foreach (var number in RuleNumbers(valueObject, docs))
                map.Append("  - ").Append(number).Append('\n');
        }
    }

    // - `Receipt` (inside `Ledger`) — summary
    //   - `IsLarge(int threshold)` → `bool`
    private static void WriteEntities(StringBuilder map, IEnumerable<Type> entities, Type[] aggregates, Summaries docs, Behavior behavior)
    {
        var any = false;
        foreach (var entity in entities)
        {
            if (!any)
                map.Append("\n## Entities\n\n");
            any = true;

            var owners = aggregates.Where(aggregate => aggregate.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(field => field.FieldType == entity || field.FieldType.GetGenericArguments().Contains(entity)));
            var inside = string.Join(", ", owners.Select(owner => $"`{owner.Name}`"));
            WriteRules(map, entity, inside.Length > 0 ? $"- `{entity.Name}` (inside {inside})" : $"- `{entity.Name}`", docs, behavior);
        }
    }

    // - `Calendar` — summary
    //   - `Clash(Meetup first, Meetup second)` → `bool`
    private static void WriteServices(StringBuilder map, IEnumerable<Type> services, Summaries docs, Behavior behavior)
    {
        var any = false;
        foreach (var service in services)
        {
            if (!any)
                map.Append("\n## Domain services and facts\n\n");
            any = true;

            // What it is built from: the parameters of its public constructor, not every property it shows.
            var constructor = service.GetConstructors().MaxBy(constructor => constructor.GetParameters().Length);
            var data = string.Join(", ", constructor?.GetParameters().Select(parameter => $"{Name(Nullability.Create(parameter))} {parameter.Name}") ?? []);
            WriteRules(map, service, data.Length > 0 ? $"- `{service.Name}({data})`" : $"- `{service.Name}`", docs, behavior);
        }
    }

    // A type with its summary, then its numbers (`LoanPeriod` = 14 days), its conditions (`HasUnpaidFines` → `bool`)
    // and its operations. A number a rule uses belongs on the map wherever it lives (probe4-a Н1).
    private static void WriteRules(StringBuilder map, Type type, string line, Summaries docs, Behavior behavior)
    {
        map.Append(line);
        if (docs.Of(type) is { } summary)
            map.Append(" — ").Append(summary);
        map.Append('\n');
        foreach (var number in RuleNumbers(type, docs))
            map.Append("  - ").Append(number).Append('\n');
        foreach (var condition in Behavior.Conditions(type))
        {
            map.Append($"  - `{condition.Name}` → `bool`");
            if (docs.Of(condition) is { } said)
                map.Append(" — ").Append(said);
            map.Append('\n');
        }

        foreach (var operation in Operations(type))
            WriteOperation(map, operation, "  ", docs, behavior);
    }

    private static void WriteEvents(StringBuilder map, IEnumerable<Type> events, Summaries docs, Behavior behavior)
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
            var handlers = behavior.EventHandlersOf(@event).Select(handler => $"`{handler.Handler.Name}`").ToArray();
            if (handlers.Length > 0)
                map.Append($"  - handled by {string.Join(", ", handlers)}\n");
        }
    }

    private static void WriteErrors(StringBuilder map, Assembly[] assemblies)
    {
        var entries = ErrorCatalog.Scan(assemblies).OrderBy(entry => entry.Code, StringComparer.Ordinal).ToArray();
        if (entries.Length == 0)
            return;

        map.Append("\n## Errors\n\n");
        map.Append("| Code | HTTP | Error | Details |\n|---|---|---|---|\n");
        foreach (var entry in entries)
        {
            var details = entry.Type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => entry.DetailKeys.Contains(CamelCase(property.Name)))
                .OrderBy(property => property.MetadataToken)
                .Select(property => $"`{CamelCase(property.Name)}`: {Name(Unwrapped(property.PropertyType))}");
            map.Append($"| `{entry.Code}` | {ErrorHttpStatus.Of(entry.Code)} | `{entry.Type.Name}` | {string.Join(", ", details)} |\n");
        }
    }

    // ### PlaceOrderCommand
    //
    // `PlaceOrderCommand(Guid CustomerId, …)` → `Guid` — summary
    //
    // Calls `OrderLine.Create`, `Order.Place`. Raises `OrderPlacedDomainEvent`.
    //
    // | Answer | HTTP | Field | Error | From |
    private static void WriteUseCases(StringBuilder map, string title, IEnumerable<Type> requests, Summaries docs, Behavior behavior)
    {
        var any = false;
        foreach (var request in requests)
        {
            if (!any)
                map.Append($"\n## {title}\n");
            any = true;

            map.Append($"\n### {request.Name}\n\n");
            map.Append($"`{request.Name}({Data(request)})`");
            if (ResultOf(request) is { } result)
                map.Append($" → `{Name(result)}`");
            if (docs.Of(request) is { } summary)
                map.Append(" — ").Append(summary);
            map.Append('\n');

            var facts = behavior.UseCase(request);
            var does = new List<string>();
            if (facts.Calls.Count > 0)
                does.Add("Calls " + string.Join(", ", facts.Calls.Select(call => $"`{call}`")) + ".");
            if (facts.Events.Count > 0)
                does.Add("Raises " + string.Join(", ", facts.Events.Select(@event => $"`{@event.Name}`")) + ".");
            if (facts.Published.Count > 0)
                does.Add("Publishes " + string.Join(", ", facts.Published.Select(@event => $"`{@event.Name}`")) + ".");
            if (facts.Refreshed.Count > 0)
                does.Add("Refreshes " + string.Join(", ", facts.Refreshed.Select(projection => $"`{projection.Name}`")) + ".");
            if (does.Count > 0)
                map.Append('\n').Append(string.Join(" ", does)).Append('\n');
            WriteReactions(map, facts.Reactions);
            if (ResultOf(request) is { } outcome && typeof(Outcome).IsAssignableFrom(outcome) && OutcomesOf(outcome) is { Count: > 0 } outcomes)
                map.Append("\nOutcomes: ").Append(string.Join(", ", outcomes.Select(type => $"`{type.Name}`"))).Append(".\n");

            if (facts.Answers.Count == 0 && facts.Required.Count == 0)
                continue;

            map.Append("\n| Answer | HTTP | Field | Error | From |\n|---|---|---|---|---|\n");
            if (facts.Required.Count > 0)
            {
                var required = new Koto.Domain.Errors.General.ValueIsRequired();
                var fields = string.Join(", ", facts.Required.Select(name => $"`{CamelCase(name)}`"));
                map.Append($"| `{required.Code}` | {ErrorHttpStatus.Of(required.Code)} | {fields} | `{nameof(Koto.Domain.Errors.General.ValueIsRequired)}` | binding |\n");
            }

            foreach (var answer in facts.Answers)
            {
                var code = answer.Error is null ? "validation.…" : ErrorCatalog.CodeOf(answer.Error);
                var status = answer.Error is null ? 400 : ErrorHttpStatus.Of(code);
                var field = answer.Field is null ? "" : $"`{CamelCase(answer.Field)}`";
                var error = answer.Error is null
                    ? $"rule `{answer.Rule}`"
                    : answer.Cause is null ? $"`{answer.Error.Name}`" : $"`{answer.Error.Name}` (enriches `{answer.Cause.Name}`)";
                var origin = answer.Origin is "validator" or "handler" or "endpoint" ? answer.Origin : $"`{answer.Origin}`";
                map.Append($"| `{code}` | {status} | {field} | {error} | {origin} |\n");
            }
        }
    }

    // In the same transaction:
    //
    // - `PointsSent` → `CreditTheRecipient`: changes `Account` (`Account.Receive`); raises `PointsReceived`
    //   - `PointsReceived` → `RecordTheReceipt`: …
    // - `PointsSent` → `AddToTheStatement`: refreshes `StatementProjection`
    private static void WriteReactions(StringBuilder map, IReadOnlyList<Reaction> reactions)
    {
        if (reactions.Count == 0)
            return;

        map.Append("\nIn the same transaction:\n\n");
        foreach (var reaction in reactions)
        {
            var does = new List<string>();
            var changes = reaction.Calls.Where(call => !call.IsStatic && IsAggregate(call.DeclaringType!)).GroupBy(call => call.DeclaringType!)
                .Select(owner => $"`{owner.Key.Name}` ({string.Join(", ", owner.Select(call => $"`{Behavior.NameOf(call)}`"))})").ToArray();
            var calls = reaction.Calls.Where(call => call.IsStatic || !IsAggregate(call.DeclaringType!)).Select(call => $"`{Behavior.NameOf(call)}`").ToArray();
            if (calls.Length > 0)
                does.Add("calls " + string.Join(", ", calls));
            if (changes.Length > 0)
                does.Add("changes " + string.Join(", ", changes));
            if (reaction.Events.Count > 0)
                does.Add("raises " + string.Join(", ", reaction.Events.Select(@event =>
                    reaction.Loops.Contains(@event) ? $"`{@event.Name}` (a loop: the commit stops it)" : $"`{@event.Name}`")));
            if (reaction.Published.Count > 0)
                does.Add("publishes " + string.Join(", ", reaction.Published.Select(@event => $"`{@event.Name}`")));
            if (reaction.Refreshed.Count > 0)
                does.Add("refreshes " + string.Join(", ", reaction.Refreshed.Select(projection => $"`{projection.Name}`")));

            map.Append(new string(' ', 2 * reaction.Depth)).Append($"- `{reaction.Event.Name}` → `{reaction.Handler.Name}`");
            map.Append(does.Count > 0 ? ": " + string.Join("; ", does) : "").Append('\n');
        }
    }

    // ── What counts as what ────────────────────────────────────────────────────

    private static IEnumerable<string> RuleNumbers(Type type, Summaries docs)
    {
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                     .Where(field => field.IsLiteral || field.IsInitOnly)
                     .OrderBy(field => field.MetadataToken))
        {
            var value = field.GetValue(null) is TimeSpan span
                ? Words(span)
                : Convert.ToString(field.GetValue(null), System.Globalization.CultureInfo.InvariantCulture);
            var line = $"`{field.Name}` = {value}";
            yield return docs.Of(field) is { } summary ? $"{line} — {summary}" : line;
        }
    }

    // 01:30:00 → "1 hour 30 minutes"; 14.00:00:00 → "14 days".
    private static string Words(TimeSpan span)
    {
        if (span == TimeSpan.Zero)
            return "0 seconds";

        var parts = new List<string>();
        Add(Math.Abs(span.Days), "day");
        Add(Math.Abs(span.Hours), "hour");
        Add(Math.Abs(span.Minutes), "minute");
        Add(Math.Abs(span.Seconds), "second");
        Add(Math.Abs(span.Milliseconds), "millisecond");
        return (span < TimeSpan.Zero ? "minus " : "") + string.Join(" ", parts);

        void Add(int count, string unit)
        {
            if (count > 0)
                parts.Add($"{count} {unit}{(count == 1 ? "" : "s")}");
        }
    }

    private static Type? ResultOf(Type request) =>
        request.GetInterfaces()
            .Where(contract => contract.IsGenericType
                               && (contract.GetGenericTypeDefinition() == typeof(ICommand<>)
                                   || contract.GetGenericTypeDefinition() == typeof(IQuery<>)))
            .Select(contract => contract.GetGenericArguments()[0])
            .FirstOrDefault();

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

        public string? Of(PropertyInfo property) => _byMember.GetValueOrDefault($"P:{TypeId(property.DeclaringType!)}.{property.Name}");

        public string? Of(FieldInfo field) => _byMember.GetValueOrDefault($"F:{field.DeclaringType!.FullName}.{field.Name}");

        public string? Of(MethodInfo method) => _byMember.GetValueOrDefault(DocumentationId(method));

        // The id the compiler gives a method in the XML documentation:
        // M:Shop.Domain.Orders.Order.Place(Shop.Domain.Customers.CustomerId,System.Collections.Generic.IReadOnlyList{Shop.Domain.Orders.OrderLine},System.DateTimeOffset)
        private static string DocumentationId(MethodInfo method)
        {
            var name = $"M:{TypeId(method.DeclaringType!)}.{method.Name}";
            if (method.IsGenericMethodDefinition)
                name += "``" + method.GetGenericArguments().Length;
            var parameters = method.GetParameters();
            return parameters.Length == 0 ? name : $"{name}({string.Join(",", parameters.Select(p => ParameterId(p.ParameterType)))})";
        }

        private static string TypeId(Type type) => (type.FullName ?? type.Name).Replace('+', '.');

        private static string ParameterId(Type type)
        {
            if (type.IsGenericMethodParameter)
                return "``" + type.GenericParameterPosition;
            if (type.IsGenericTypeParameter)
                return "`" + type.GenericParameterPosition;
            if (type.IsByRef)
                return ParameterId(type.GetElementType()!) + "@";
            if (type.IsArray)
                return ParameterId(type.GetElementType()!) + "[]";
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                var name = TypeId(definition);
                name = name[..name.IndexOf('`', StringComparison.Ordinal)];
                return $"{name}{{{string.Join(",", type.GetGenericArguments().Select(ParameterId))}}}";
            }

            return TypeId(type);
        }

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
