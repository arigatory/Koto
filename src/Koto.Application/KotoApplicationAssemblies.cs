using System.Reflection;
using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// The assemblies scanned by <c>AddKotoApplication</c> (handlers, commands, queries and the error
/// catalog live there). Registered as a singleton so other Koto packages — e.g. the API layer's
/// error catalog checks — can inspect the same assemblies without a second configuration point.
/// </summary>
public sealed class KotoApplicationAssemblies
{
    private readonly List<Assembly> _assemblies = [];

    /// <summary>All scanned assemblies, in registration order, without duplicates.</summary>
    public IReadOnlyList<Assembly> Assemblies => _assemblies;

    internal void Add(IEnumerable<Assembly> assemblies)
    {
        foreach (var assembly in assemblies)
        {
            if (!_assemblies.Contains(assembly))
                _assemblies.Add(assembly);
        }
    }

    /// <summary>
    /// The assemblies of the service's domain: the scanned ones and those of the types their command, query and domain
    /// event handlers and their repositories mention (constructor parameters, type arguments, the aggregates of a
    /// repository interface), when built against <c>Koto.Domain</c>. An assembly the application only refers to (a
    /// neighbouring context) is not one of them. The startup check of domain events and Marten's event types read it.
    /// </summary>
    public IReadOnlyList<Assembly> DomainAssemblies => DomainAssembliesOf(_assemblies);

    internal static IReadOnlyList<Assembly> DomainAssembliesOf(IEnumerable<Assembly> scanned)
    {
        var domain = new List<Assembly>();
        var seen = new HashSet<Type>();
        foreach (var assembly in scanned)
        {
            Add(domain, assembly);
            foreach (var type in AssemblyScanning.GetLoadableTypes(assembly).Where(IsHandlerOrRepository))
            {
                var mentioned = type.GetInterfaces().SelectMany(i => i.GetGenericArguments())
                    .Concat(type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType));
                foreach (var each in mentioned)
                    Mention(each, domain, seen, depth: 0);
            }
        }

        return domain;
    }

    // A type and what it names: its type arguments and those of its interfaces (IOrderRepository : IRepository<Order, OrderId>).
    private static void Mention(Type type, List<Assembly> domain, HashSet<Type> seen, int depth)
    {
        if (depth > 3 || !seen.Add(type))
            return;
        if (BuiltAgainstTheDomain(type.Assembly))
            Add(domain, type.Assembly);
        var named = type.IsGenericType ? type.GetGenericArguments() : [];
        foreach (var each in named.Concat(type.IsInterface ? type.GetInterfaces().SelectMany(i => i.GetGenericArguments()) : []))
            Mention(each, domain, seen, depth + 1);
    }

    private static bool IsHandlerOrRepository(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() is var definition
            && (definition == typeof(ICommandHandler<>) || definition == typeof(ICommandHandler<,>)
                || definition == typeof(IQueryHandler<,>) || definition == typeof(IDomainEventHandler<>)
                || definition == typeof(IRepository<,>) || definition == typeof(IEventSourcedRepository<,>)));

    private static readonly string? DomainAssemblyName = typeof(IDomainEvent).Assembly.GetName().Name;

    private static bool BuiltAgainstTheDomain(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Any(r => r.Name == DomainAssemblyName);

    private static void Add(List<Assembly> domain, Assembly assembly)
    {
        if (!domain.Contains(assembly))
            domain.Add(assembly);
    }
}
