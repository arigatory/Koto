using System.Reflection;
using System.Runtime.CompilerServices;
using Koto.Application;
using Koto.Testing.Inspection;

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
    /// Asserts that the domain never asks for the time or makes up a value it should be given: no
    /// <c>DateTime.Now</c> / <c>UtcNow</c> / <c>Today</c>, <c>DateTimeOffset.Now</c> / <c>UtcNow</c>,
    /// <c>TimeProvider.System</c>, <c>Random</c>, and no <c>Guid.NewGuid()</c> outside the places where an identity is made:
    /// a strongly-typed id (<c>OrderId.New()</c>) and the <c>EventId</c> of a domain event. The time comes in as a parameter, <c>DateTimeOffset now</c>,
    /// so a rule can be tested at any moment and replayed with the same outcome.
    /// <para>
    /// Every method of <paramref name="domain"/> is read — lambdas, <c>async</c> methods and constructors included —
    /// and so is the part of <c>Koto.Domain</c> it calls, such as the base class of its events.
    /// </para>
    /// </summary>
    /// <param name="domain">The assembly that holds the domain model.</param>
    /// <param name="alsoAllowed">Full names of types whose reads are accepted on purpose, e.g. <c>"MyDomain.SystemClock"</c>.</param>
    /// <exception cref="InvalidOperationException">Something reads the clock; the message lists every place.</exception>
    public static void DomainShouldNotReadTheClock(Assembly domain, params string[] alsoAllowed)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(alsoAllowed);

        var found = new SortedDictionary<string, string>(StringComparer.Ordinal);   // what was found → the type that does it
        var kotoDomain = new Dictionary<MethodBase, string?>();
        foreach (var type in AssemblyScanning.GetLoadableTypes(domain))
        {
            foreach (var method in MethodBodies.DeclaredBy(type))
            {
                var place = PlaceOf(method);
                if (alsoAllowed.Contains(place.Type.FullName))
                    continue;

                foreach (var instruction in MethodBodies.Read(method))
                {
                    if (!instruction.Invokes || instruction.Member is not MethodBase target)
                        continue;

                    if (ClockRead(target, method) is { } read)
                    {
                        found[$"{place.Name} reads {read}"] = place.Type.FullName!;
                    }
                    else if (target.DeclaringType?.Assembly.GetName().Name == KotoDomain
                             && !alsoAllowed.Contains(target.DeclaringType.FullName)
                             && ClockReadInside(target, kotoDomain) is { } inside)
                    {
                        found[$"{place.Name} calls {target.DeclaringType.FullName}.{target.Name}, which reads {inside}"] = target.DeclaringType.FullName!;
                    }
                }
            }
        }

        if (found.Count == 0)
            return;

        throw new InvalidOperationException(
            $"Domain assembly '{NameOf(domain)}' must take the time and new values as parameters, but:\n" + Bullets(found.Keys) +
            "\nPass the moment in (DateTimeOffset now) and let the handler read it from TimeProvider; make new ids in the id " +
            "type (OrderId.New()). To keep a reader on purpose, name its type: " +
            "Layers.DomainShouldNotReadTheClock(assembly, \"" + found.Values.First() + "\").");
    }

    // DateTime.UtcNow and friends; Guid.NewGuid() is fine where an identity is made: inside a strongly-typed id, and
    // in the EventId of a domain event (DomainEvent creates it on first read).
    private static string? ClockRead(MethodBase target, MethodBase caller)
    {
        var owner = target.DeclaringType;
        if (owner == typeof(DateTime) && target.Name is "get_Now" or "get_UtcNow" or "get_Today")
            return "DateTime." + target.Name[4..];
        if (owner == typeof(DateTimeOffset) && target.Name is "get_Now" or "get_UtcNow")
            return "DateTimeOffset." + target.Name[4..];
        if (owner == typeof(TimeProvider) && target.Name == "get_System")
            return "TimeProvider.System";
        if (owner == typeof(Random) && (target.Name == "get_Shared" || target is ConstructorInfo))
            return "Random";
        if (owner == typeof(Guid) && target.Name is "NewGuid" or "CreateVersion7" && !MakesAnIdentity(caller))
            return "Guid." + target.Name;
        return null;
    }

    private static bool MakesAnIdentity(MethodBase method)
    {
        var type = method.DeclaringType;
        while (type is { DeclaringType: { } owner } && type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            type = owner;
        if (method.Name == "get_EventId" && type is not null && typeof(Koto.Domain.IDomainEvent).IsAssignableFrom(type))
            return true;

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(Koto.Domain.StronglyTypedId<>))
                return true;
        }

        return false;
    }

    // A method of Koto.Domain the domain calls, followed inside Koto.Domain: does it read the clock?
    private static string? ClockReadInside(MethodBase method, Dictionary<MethodBase, string?> known)
    {
        method = MethodBodies.Definition(method);
        if (known.TryGetValue(method, out var answer))
            return answer;

        known[method] = null;
        foreach (var instruction in MethodBodies.Read(MethodBodies.Body(method)))
        {
            if (!instruction.Invokes || instruction.Member is not MethodBase target)
                continue;
            answer = ClockRead(target, method)
                     ?? (target.DeclaringType?.Assembly.GetName().Name == KotoDomain ? ClockReadInside(target, known) : null);
            if (answer is not null)
                break;
        }

        known[method] = answer;
        return answer;
    }

    // Where a piece of code lives, as a reader names it: a lambda or an async method's state machine belongs to the
    // method it was written in.
    private static (Type Type, string Name) PlaceOf(MethodBase method)
    {
        var type = method.DeclaringType!;
        var name = Written(method.Name) ?? method.Name;
        while (type.DeclaringType is { } owner && type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
        {
            if (method.Name == "MoveNext" && Written(type.Name) is { } machine)
                name = machine;
            type = owner;
        }

        name = name is ".ctor" or ".cctor" ? "constructor" : name;
        return (type, $"{type.FullName}.{name}");
    }

    // "<Later>b__2_0" → "Later"; "<>c" → null.
    private static string? Written(string generated)
    {
        var open = generated.IndexOf('<', StringComparison.Ordinal);
        var close = generated.IndexOf('>', StringComparison.Ordinal);
        return open == 0 && close > 1 ? generated[1..close] : null;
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
