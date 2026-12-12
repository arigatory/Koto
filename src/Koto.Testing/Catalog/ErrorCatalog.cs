using System.Reflection;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Inspection;

namespace Koto.Testing.Catalog;

/// <summary>One error record found in the catalog: its type, code, a sample message and the keys it contributes to <c>details</c>.</summary>
/// <param name="Type">The error record type.</param>
/// <param name="Code">Its error code.</param>
/// <param name="Message">A sample message (built from stub constructor arguments).</param>
/// <param name="DetailKeys">The camelCase keys of its details, i.e. the data contract clients can rely on.</param>
public sealed record ErrorCatalogEntry(Type Type, string Code, string Message, IReadOnlyList<string> DetailKeys);

/// <summary>
/// Reads the error catalog of your assemblies — every concrete record deriving from <see cref="Error"/> —
/// by instantiating each one with stub constructor arguments. Use <see cref="ShouldBeValid"/> as a unit
/// test: codes follow the format, are unique across types, and every record can be constructed.
/// </summary>
public static class ErrorCatalog
{
    /// <summary>Scans <paramref name="assemblies"/> and returns one entry per concrete error record.</summary>
    public static IReadOnlyList<ErrorCatalogEntry> Scan(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        var entries = new List<ErrorCatalogEntry>();
        foreach (var type in ErrorTypes(assemblies))
        {
            var instance = Instantiate(type);
            entries.Add(new ErrorCatalogEntry(type, instance.Code, instance.Message, ErrorDetails.Of(instance).Keys.ToArray()));
        }

        return entries;
    }

    /// <summary>
    /// Fails with one <see cref="InvalidOperationException"/> listing every problem: a record whose
    /// constructor throws, a code that does not match <see cref="ErrorCode.Pattern"/>, or a code shared
    /// by several record types. Typed enrichments (records deriving from <see cref="EnrichedError"/>) report
    /// their cause's code by design and are not counted as duplicates.
    /// </summary>
    public static void ShouldBeValid(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        var problems = new List<string>();
        var byCode = new Dictionary<string, List<Type>>(StringComparer.Ordinal);

        foreach (var type in ErrorTypes(assemblies))
        {
            Error instance;
            try
            {
                instance = Instantiate(type);
            }
            catch (InvalidOperationException ex)
            {
                problems.Add($"{type.FullName}: cannot be constructed ({ex.Message})");
                continue;
            }

            if (!ErrorCode.IsValid(instance.Code))
                problems.Add($"{type.FullName}: code '{instance.Code}' does not match {ErrorCode.Pattern}");

            // A typed enrichment (record deriving from EnrichedError) reports its cause's code by design:
            // it is a fuller version of that error, not a second definition of the code.
            if (typeof(EnrichedError).IsAssignableFrom(type))
                continue;

            if (!byCode.TryGetValue(instance.Code, out var types))
                byCode[instance.Code] = types = [];
            types.Add(type);
        }

        foreach (var (code, types) in byCode.Where(kv => kv.Value.Count > 1))
            problems.Add($"code '{code}' is defined by {types.Count} types: {string.Join(", ", types.Select(t => t.Name))}");

        if (problems.Count > 0)
            throw new InvalidOperationException("Error catalog problems:\n - " + string.Join("\n - ", problems));
    }

    /// <summary>
    /// Asserts that every error of the catalog in <paramref name="catalogs"/> is named by a test in
    /// <paramref name="tests"/>: <c>.Should().BeFailureWith&lt;T&gt;()</c>, <c>.Should().HaveError&lt;T&gt;()</c>, a
    /// scenario step <c>Fails&lt;T&gt;(…)</c>, an HTTP refusal <c>response.Should().BeRefusalWith&lt;T&gt;()</c>
    /// (Koto.Testing.Integration: an error only an endpoint answers), or the same by code where the code is the contract
    /// (<c>BeFailureWith("orders.order.not-found")</c>, <c>Fails(command, "…")</c>). Only code a test runs counts: a test
    /// method (xUnit, NUnit, MSTest, TUnit; a skipped one does not run) and what it calls in the test assembly.
    /// An error no test names is a rule nobody has seen refuse:
    /// <code>
    /// [Fact]
    /// public void Every_error_is_tested() =>
    ///     ErrorCatalog.ShouldBeCovered(typeof(OrderTests).Assembly, typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
    /// </code>
    /// The test assembly is read as compiled code: nothing runs.
    /// </summary>
    /// <param name="tests">The assembly with the tests, e.g. <c>typeof(OrderTests).Assembly</c>.</param>
    /// <param name="catalogs">The assemblies whose errors must be covered: the domain and the use cases.</param>
    /// <exception cref="ArgumentException">No catalog assembly is given.</exception>
    /// <exception cref="InvalidOperationException">Some errors are named by no test; the message lists them.</exception>
    public static void ShouldBeCovered(Assembly tests, params Assembly[] catalogs)
    {
        ArgumentNullException.ThrowIfNull(tests);
        ArgumentNullException.ThrowIfNull(catalogs);
        if (catalogs.Length == 0)
            throw new ArgumentException("Name the assemblies whose errors the tests should cover.", nameof(catalogs));

        var catalog = ErrorTypes(catalogs).ToList();
        var named = NamedByTests(tests, catalog);
        var missing = catalog.Where(type => !named.Contains(type)).ToList();
        if (missing.Count == 0)
            return;

        var lines = missing.Select(type => $"{type.Name} ({CodeOf(type)})");
        throw new InvalidOperationException(
            $"Every error should be named by a test, but no test in '{tests.GetName().Name}' names:\n - " +
            string.Join("\n - ", lines) +
            $"\nWrite a test that ends in .Should().BeFailureWith<{missing[0].Name}>() (or HaveError<{missing[0].Name}>(), " +
            $"a scenario step Fails<{missing[0].Name}>(…), or over HTTP response.Should().BeRefusalWith<{missing[0].Name}>()).");
    }

    /// <summary>
    /// Asserts that a handler never answers an error in its short form when a fuller one exists: when a record
    /// derives from <see cref="EnrichedError"/> and takes an error <c>X</c>
    /// (<c>MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeId)</c>), every handler that can answer
    /// <c>X</c> must build it — usually <c>errors.Enrich&lt;X&gt;(x =&gt; new Fuller(x, …))</c>.
    /// The same contract the API checks at run time on a concrete refusal, checked here for every handler at once,
    /// by reading which errors each handler can reach.
    /// </summary>
    /// <param name="assemblies">The domain and the use cases.</param>
    /// <exception cref="InvalidOperationException">A handler can answer a short form; the message lists every case.</exception>
    public static void EnrichmentShouldBeComplete(params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        var behavior = new Behavior(assemblies);
        var fuller = Behavior.FullerForms(behavior.Types).ToList();
        if (fuller.Count == 0)
            return;

        var problems = new List<string>();
        foreach (var (handler, request, _) in behavior.Handlers().OrderBy(h => h.Handler.Name, StringComparer.Ordinal))
        {
            var facts = behavior.UseCase(request);
            foreach (var answer in facts.Answers.Where(answer => answer.Error is not null && answer.Cause is null))
            {
                var form = fuller.FirstOrDefault(form => form.Cause.IsAssignableFrom(answer.Error));
                if (form.Fuller is null || facts.Enriched.Any(enriched => enriched.IsAssignableFrom(answer.Error)))
                    continue;

                var name = answer.Error!.Name;
                problems.Add(
                    $"{handler.Name} can answer {name} (from {answer.Origin}), but {form.Fuller.Name} adds data clients rely on: " +
                    $"build it in the handler — errors.Enrich<{name}>(x => new {form.Fuller.Name}(x, …)).");
            }
        }

        if (problems.Count > 0)
            throw new InvalidOperationException("Errors that reach clients without their fuller form:\n - " + string.Join("\n - ", problems));
    }

    // Attributes that make a method a test: xUnit (Fact, Theory), NUnit (Test, TestCase, TestCaseSource, Theory),
    // MSTest (TestMethod, DataTestMethod), TUnit (Test). Derived attributes count too.
    private static readonly HashSet<string> TestAttributes = new(StringComparer.Ordinal)
    {
        "Xunit.FactAttribute",
        "NUnit.Framework.TestAttribute", "NUnit.Framework.TestCaseAttribute", "NUnit.Framework.TestCaseSourceAttribute",
        "NUnit.Framework.TheoryAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute",
        "TUnit.Core.TestAttribute",
    };

    // Attributes that keep a test from running.
    private static readonly HashSet<string> SkipAttributes = new(StringComparer.Ordinal)
    {
        "NUnit.Framework.IgnoreAttribute", "NUnit.Framework.ExplicitAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.IgnoreAttribute",
        "TUnit.Core.SkipAttribute",
    };

    // The assertions that name an error: by type (BeFailureWith<T>, HaveError<T>, Scenario.Fails<T>, and over HTTP
    // BeRefusalWith<T> of Koto.Testing.Integration) or by code (BeFailureWith("…"), HaveErrors("…", …), Scenario.Fails(…, "…")).
    private static readonly HashSet<string> Naming = new(StringComparer.Ordinal) { "BeFailureWith", "HaveError", "HaveErrors", "Fails", "BeRefusalWith" };

    // The assemblies whose assertions name errors: this one and Koto.Testing.Integration, which this one does not reference.
    private static bool NamesErrors(Assembly assembly) =>
        assembly == typeof(ErrorCatalog).Assembly || assembly.GetName().Name == "Koto.Testing.Integration";

    // The errors the tests name in code that runs: the test methods (not skipped) and what they call in the test
    // assembly — helpers, lambdas, local functions, the test class's constructor. A helper nobody calls names nothing.
    private static HashSet<Type> NamedByTests(Assembly tests, IReadOnlyList<Type> catalog)
    {
        var byCode = new Dictionary<string, Type>(StringComparer.Ordinal);
        foreach (var type in catalog)
            byCode.TryAdd(CodeOf(type), type);

        var named = new HashSet<Type>();
        var reached = new HashSet<MethodBase>();
        var pending = new Stack<MethodBase>();
        foreach (var test in TestMethods(tests))
        {
            if (reached.Add(test)) pending.Push(test);
            foreach (var constructor in test.DeclaringType!.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (reached.Add(constructor)) pending.Push(constructor);
            }
        }

        while (pending.Count > 0)
        {
            var method = pending.Pop();
            var texts = new List<string>(StringArguments(method));
            var namesByCode = false;
            foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
            {
                if (instruction.Text is { } text)
                    texts.Add(text);
                if (!instruction.Invokes || instruction.Member is not MethodBase target)
                    continue;

                if (target.DeclaringType?.Assembly is { } declaring && NamesErrors(declaring) && Naming.Contains(target.Name))
                {
                    if (target is MethodInfo { IsGenericMethod: true } generic)
                        named.UnionWith(generic.GetGenericArguments().Where(type => typeof(Error).IsAssignableFrom(type)));
                    else
                        namesByCode = true;
                    continue;
                }

                if (target.DeclaringType?.Assembly == tests)
                {
                    var definition = MethodBodies.Definition(target);
                    if (reached.Add(definition)) pending.Push(definition);
                }
            }

            if (namesByCode)
                named.UnionWith(texts.Where(byCode.ContainsKey).Select(code => byCode[code]));
        }

        return named;
    }

    private static IEnumerable<MethodBase> TestMethods(Assembly tests) =>
        from type in AssemblyScanning.GetLoadableTypes(tests)
        where !Skipped(type.GetCustomAttributesData())
        from method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
        let attributes = method.GetCustomAttributesData()
        where attributes.Any(IsTest) && !Skipped(attributes)
        select (MethodBase)method;

    private static bool IsTest(CustomAttributeData attribute)
    {
        for (var type = attribute.AttributeType; type is not null; type = type.BaseType)
        {
            if (type.FullName is { } name && TestAttributes.Contains(name))
                return true;
        }

        return false;
    }

    // [Fact(Skip = "…")], [Ignore], [Skip]: the test does not run.
    private static bool Skipped(IList<CustomAttributeData> attributes) =>
        attributes.Any(attribute =>
            (attribute.AttributeType.FullName is { } name && SkipAttributes.Contains(name))
            || (IsTest(attribute) && attribute.NamedArguments.Any(argument =>
                argument.MemberName == "Skip" && argument.TypedValue.Value is string { Length: > 0 })));

    // The strings a test's attributes hand it, e.g. [InlineData("shop.order.not-found")].
    private static IEnumerable<string> StringArguments(MethodBase method) =>
        method.GetCustomAttributesData()
            .SelectMany(attribute => attribute.ConstructorArguments)
            .SelectMany(argument => argument.Value is IReadOnlyCollection<CustomAttributeTypedArgument> items ? items : [argument])
            .Select(argument => argument.Value)
            .OfType<string>();

    internal static string CodeOf(Type type)
    {
        try
        {
            return Instantiate(type).Code;
        }
        catch (InvalidOperationException)
        {
            return "code unknown";
        }
    }

    /// <summary>Stand-in for abstract error parameters (e.g. the <c>Inner</c> of an enriched record).</summary>
    private sealed record StubError() : Error("koto.catalog.stub", "Stub error.");

    // The generic EnrichedError wrapper is not a catalog entry (its code comes from the inner error);
    // typed records deriving from it are.
    private static IEnumerable<Type> ErrorTypes(IEnumerable<Assembly> assemblies) =>
        assemblies
            .SelectMany(AssemblyScanning.GetLoadableTypes)
            .Where(t => typeof(Error).IsAssignableFrom(t) && !t.IsAbstract && !t.IsGenericTypeDefinition
                        && t != typeof(EnrichedError) && t != typeof(StubError))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

    private static Error Instantiate(Type type)
    {
        var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(c => !c.IsPrivate || type.IsNested)
            .OrderByDescending(c => c.GetParameters().Length)
            .FirstOrDefault(c => !c.GetParameters().Any(p => p.ParameterType == type))
            ?? throw new InvalidOperationException($"{type.FullName} has no usable constructor.");
        var arguments = constructor.GetParameters().Select(p => Stub(p.ParameterType, p.Name)).ToArray();
        try
        {
            return (Error)constructor.Invoke(arguments);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new InvalidOperationException(
                $"{type.FullName} could not be constructed with stub arguments: {ex.InnerException.Message}", ex.InnerException);
        }
    }

    private static object? Stub(Type type, string? parameterName)
    {
        // A parameter literally named "code" on an error record is its error code: give it a valid one.
        if (type == typeof(string))
            return string.Equals(parameterName, "code", StringComparison.OrdinalIgnoreCase) ? "stub.error.code" : "x";
        if (type == typeof(Error)) return new StubError();
        if (type == typeof(EnrichedError)) return EnrichedError.From(new StubError());
        if (type == typeof(bool)) return false;
        if (type == typeof(Guid)) return Guid.Empty;
        if (type == typeof(DateTime)) return DateTime.UnixEpoch;
        if (type == typeof(DateTimeOffset)) return DateTimeOffset.UnixEpoch;
        if (type == typeof(TimeSpan)) return TimeSpan.Zero;
        if (type.IsEnum) return Enum.GetValues(type).Cast<object>().FirstOrDefault() ?? Activator.CreateInstance(type);
        if (type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(byte)
            || type == typeof(decimal) || type == typeof(double) || type == typeof(float))
        {
            return Convert.ChangeType(1, type, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (typeof(Error).IsAssignableFrom(type) && !type.IsAbstract) return Instantiate(type);
        if (Nullable.GetUnderlyingType(type) is not null || !type.IsValueType) return null;
        return Activator.CreateInstance(type);
    }
}
