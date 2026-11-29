using System.Reflection;
using System.Runtime.CompilerServices;
using Koto.Application;

namespace Koto.Testing.Architecture;

/// <summary>
/// Keeps the layers honest with one test each. The checks read what the compiler recorded in the
/// assembly, so they need no extra packages:
/// <code>
/// [Fact]
/// public void Domain_is_pure() =>
///     Layers.DomainShouldBePure(typeof(Order).Assembly);
///
/// [Fact]
/// public void Application_knows_no_infrastructure() =>
///     Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);
/// </code>
/// </summary>
public static class Layers
{
    private const string KotoDomain = "Koto.Domain";

    // Parts of the base class library a domain has no business with: storage, HTTP, wire formats.
    private static readonly string[] InfrastructureInsideTheBcl = ["System.Data", "System.Net.Http", "System.Text.Json"];

    private static readonly string[] BclOutsideSystem =
        ["netstandard", "mscorlib", "Microsoft.CSharp", "Microsoft.VisualBasic.Core", "Microsoft.Win32"];

    private static readonly string[] WellKnownInfrastructure =
    [
        // persistence
        "Microsoft.EntityFrameworkCore", "Npgsql", "Microsoft.Data.SqlClient", "Microsoft.Data.Sqlite", "Dapper",
        "Marten", "Weasel", "MongoDB", "StackExchange.Redis", "System.Data",
        // messaging and scheduling
        "Wolverine", "Confluent.Kafka", "RabbitMQ.Client", "Quartz",
        // web and outbound HTTP
        "Microsoft.AspNetCore", "FastEndpoints", "System.Net.Http",
        // logging and telemetry backends (the abstractions in Microsoft.Extensions.* are fine)
        "Serilog", "OpenTelemetry",
        // the Koto packages that wrap all of the above
        "Koto.Infrastructure", "Koto.EventSourcing", "Koto.Messaging", "Koto.Api", "Koto.Scheduling", "Koto.Observability",
    ];

    /// <summary>
    /// Assembly names of well-known infrastructure (EF Core, Npgsql, Marten, Wolverine, Kafka, ASP.NET Core,
    /// HTTP clients, logging backends and the Koto packages that wrap them) — the usual argument for
    /// <see cref="ShouldNotReference"/>. A fresh copy on every call: extend or trim it freely, e.g.
    /// <c>[.. Layers.Infrastructure, "MyCompany.Legacy"]</c>.
    /// </summary>
    public static string[] Infrastructure => [.. WellKnownInfrastructure];

    /// <summary>
    /// Asserts that a domain assembly depends only on the base class library and <c>Koto.Domain</c>.
    /// Storage, HTTP and JSON parts of the base class library count as infrastructure too.
    /// A name in <paramref name="alsoAllowed"/> (for example a shared kernel) is accepted together with
    /// its sub-assemblies — the exception is then written down in the test itself.
    /// </summary>
    /// <param name="domain">The assembly that holds the domain model, e.g. <c>typeof(Order).Assembly</c>.</param>
    /// <param name="alsoAllowed">Assembly names the domain may reference on purpose.</param>
    /// <exception cref="InvalidOperationException">The assembly references something else; the message lists every such reference.</exception>
    public static void DomainShouldBePure(Assembly domain, params string[] alsoAllowed)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(alsoAllowed);

        var forbidden = ReferencesOf(domain).Where(name => !IsAllowedInDomain(name, alsoAllowed)).ToArray();
        if (forbidden.Length == 0)
            return;

        throw new InvalidOperationException(
            $"Domain assembly '{NameOf(domain)}' must depend only on the base class library and {KotoDomain}, but it references:\n" +
            Bullets(forbidden) +
            "\nMove the code that needs them to the application or infrastructure layer. To keep a reference on purpose, " +
            "name it: Layers.DomainShouldBePure(assembly, \"" + forbidden[0] + "\").");
    }

    /// <summary>
    /// The same rule for a domain that shares its project with other layers (vertical slices): every type in
    /// <paramref name="domainNamespace"/> and below may mention — as a base type, an interface, a member type,
    /// a parameter or an attribute — only types of that namespace, of the base class library and of
    /// <c>Koto.Domain</c>.
    /// <para>
    /// Method bodies are not inspected. For the full guarantee keep the domain in a project of its own and
    /// use <see cref="DomainShouldBePure"/>: there the compiler records every dependency.
    /// </para>
    /// </summary>
    /// <param name="assembly">The assembly that contains the domain namespace.</param>
    /// <param name="domainNamespace">The root namespace of the domain model, e.g. <c>"MyService.Domain"</c>.</param>
    /// <param name="alsoAllowed">Assembly names the domain may use on purpose.</param>
    /// <exception cref="ArgumentException">No type lives in <paramref name="domainNamespace"/> — most likely a typo.</exception>
    /// <exception cref="InvalidOperationException">A domain type depends on something outside; the message lists every case.</exception>
    public static void DomainNamespaceShouldBePure(Assembly assembly, string domainNamespace, params string[] alsoAllowed)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(domainNamespace);
        ArgumentNullException.ThrowIfNull(alsoAllowed);

        var domainTypes = AssemblyScanning.GetLoadableTypes(assembly)
            .Where(type => IsInNamespace(type, domainNamespace))
            .ToArray();
        if (domainTypes.Length == 0)
            throw new ArgumentException(
                $"No types found in namespace '{domainNamespace}' of assembly '{NameOf(assembly)}'. Check the spelling.",
                nameof(domainNamespace));

        var violations = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var type in domainTypes)
        {
            foreach (var dependency in DependenciesOf(type))
            {
                if (dependency.Assembly == assembly)
                {
                    if (!IsInNamespace(dependency, domainNamespace) && !dependency.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
                        violations.Add($"{Describe(type)} depends on {dependency.FullName}, which is outside '{domainNamespace}'");
                }
                else if (!IsAllowedInDomain(NameOf(dependency.Assembly), alsoAllowed))
                {
                    violations.Add($"{Describe(type)} depends on {dependency.FullName} ({NameOf(dependency.Assembly)})");
                }
            }
        }

        if (violations.Count == 0)
            return;

        throw new InvalidOperationException(
            $"Namespace '{domainNamespace}' must depend only on itself, the base class library and {KotoDomain}, but:\n" +
            Bullets(violations) +
            "\nMove the dependency out of the domain model, or allow its assembly on purpose: " +
            "Layers.DomainNamespaceShouldBePure(assembly, \"" + domainNamespace + "\", \"AssemblyName\").");
    }

    /// <summary>
    /// Asserts that <paramref name="assembly"/> references none of <paramref name="forbidden"/>. A name also
    /// covers its sub-assemblies: <c>"Microsoft.EntityFrameworkCore"</c> forbids
    /// <c>Microsoft.EntityFrameworkCore.Relational</c> as well. Pass <see cref="Infrastructure"/> to keep an
    /// application layer free of infrastructure.
    /// </summary>
    /// <exception cref="InvalidOperationException">A forbidden reference exists; the message lists every one.</exception>
    public static void ShouldNotReference(Assembly assembly, params string[] forbidden)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(forbidden);

        var found = ReferencesOf(assembly).Where(name => MatchesAny(name, forbidden)).ToArray();
        if (found.Length == 0)
            return;

        throw new InvalidOperationException(
            $"Assembly '{NameOf(assembly)}' must not reference:\n" + Bullets(found) +
            "\nDepend on an interface this layer owns and implement it in the layer that may know these packages.");
    }

    private static bool IsAllowedInDomain(string assemblyName, string[] alsoAllowed)
    {
        if (MatchesAny(assemblyName, alsoAllowed))
            return true;
        if (assemblyName == KotoDomain)
            return true;
        return IsBaseClassLibrary(assemblyName) && !MatchesAny(assemblyName, InfrastructureInsideTheBcl);
    }

    private static bool IsBaseClassLibrary(string assemblyName) =>
        Matches(assemblyName, "System") || MatchesAny(assemblyName, BclOutsideSystem);

    private static bool MatchesAny(string assemblyName, string[] names) =>
        names.Any(name => Matches(assemblyName, name));

    // "Marten" covers "Marten" and "Marten.Something", never "MartenLookAlike".
    private static bool Matches(string assemblyName, string name) =>
        assemblyName.Equals(name, StringComparison.Ordinal)
        || assemblyName.StartsWith(name + ".", StringComparison.Ordinal);

    private static bool IsInNamespace(Type type, string rootNamespace) =>
        type.Namespace is { } ns && Matches(ns, rootNamespace);

    private static IEnumerable<string> ReferencesOf(Assembly assembly) =>
        assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name ?? "")
            .Where(name => name.Length > 0)
            .Order(StringComparer.Ordinal);

    private static string NameOf(Assembly assembly) => assembly.GetName().Name ?? assembly.ToString();

    private static string Bullets(IEnumerable<string> lines) => string.Join("\n", lines.Select(line => " - " + line));

    // Closures and state machines are nested in the type that owns the code: report the owner.
    private static string Describe(Type type)
    {
        while (type.DeclaringType is { } owner && type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            type = owner;
        return type.FullName ?? type.Name;
    }

    /// <summary>Every type <paramref name="type"/> mentions in its own declaration and in the signatures of its members.</summary>
    private static HashSet<Type> DependenciesOf(Type type)
    {
        const BindingFlags declared =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        var found = new HashSet<Type>();

        Add(type.BaseType);
        foreach (var contract in type.GetInterfaces())
            Add(contract);
        AddAttributes(type.GetCustomAttributesData());

        foreach (var field in type.GetFields(declared))
        {
            Add(field.FieldType);
            AddAttributes(field.GetCustomAttributesData());
        }

        foreach (var property in type.GetProperties(declared))
        {
            Add(property.PropertyType);
            AddAttributes(property.GetCustomAttributesData());
        }

        foreach (var @event in type.GetEvents(declared))
            Add(@event.EventHandlerType);

        foreach (var constructor in type.GetConstructors(declared))
        {
            AddParameters(constructor.GetParameters());
            AddAttributes(constructor.GetCustomAttributesData());
        }

        foreach (var method in type.GetMethods(declared))
        {
            Add(method.ReturnType);
            AddParameters(method.GetParameters());
            AddAttributes(method.GetCustomAttributesData());
        }

        found.Remove(type);
        return found;

        void AddParameters(ParameterInfo[] parameters)
        {
            foreach (var parameter in parameters)
            {
                Add(parameter.ParameterType);
                AddAttributes(parameter.GetCustomAttributesData());
            }
        }

        void AddAttributes(IList<CustomAttributeData> attributes)
        {
            foreach (var attribute in attributes)
                Add(attribute.AttributeType);
        }

        void Add(Type? dependency)
        {
            if (dependency is null || dependency.IsGenericParameter)
                return;

            if (dependency.HasElementType)
            {
                Add(dependency.GetElementType());
                return;
            }

            if (dependency.IsGenericType)
            {
                foreach (var argument in dependency.GetGenericArguments())
                    Add(argument);
                dependency = dependency.GetGenericTypeDefinition();
            }

            found.Add(dependency);
        }
    }
}
