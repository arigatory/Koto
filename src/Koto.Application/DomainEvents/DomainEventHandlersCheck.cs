using System.Reflection;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Every domain event has a handler or says it has none (ADR-040): an event an author meant to react to and forgot is
/// otherwise a rule that silently never runs. The events checked are the concrete <see cref="IDomainEvent"/> types of
/// the scanned assemblies and of the assemblies they reference (the domain); an event marked
/// <see cref="NoHandlerAttribute"/> must have no handler, the others at least one.
/// </summary>
internal sealed class DomainEventHandlersCheck : IKotoStartupCheck
{
    private static readonly string? DomainAssembly = typeof(IDomainEvent).Assembly.GetName().Name;

    public IEnumerable<string> FindProblems(KotoStartupContext context)
    {
        if (context.Services.GetService<IServiceProviderIsService>() is not { } registered)
            yield break;

        foreach (var eventType in EventTypes(context.Assemblies))
        {
            var handled = registered.IsService(typeof(IDomainEventHandler<>).MakeGenericType(eventType));
            var marked = eventType.IsDefined(typeof(NoHandlerAttribute), inherit: false);
            if (!handled && !marked)
            {
                yield return
                    $"domain event {eventType.FullName} has no handler, so the rule it stands for would never run. Add an " +
                    $"IDomainEventHandler<{eventType.Name}> in an assembly passed to AddKotoApplication, or mark the event " +
                    "[NoHandler] if nothing in the service reacts to it.";
            }
            else if (handled && marked)
            {
                yield return
                    $"domain event {eventType.FullName} is marked [NoHandler] but has a handler: remove the mark.";
            }
        }
    }

    private static IEnumerable<Type> EventTypes(IEnumerable<Assembly> scanned)
    {
        var assemblies = new HashSet<Assembly>();
        foreach (var assembly in scanned)
        {
            assemblies.Add(assembly);
            // Only an assembly built against Koto.Domain can declare a domain event.
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (Load(reference) is { } referenced
                    && referenced.GetReferencedAssemblies().Any(r => r.Name == DomainAssembly))
                    assemblies.Add(referenced);
            }
        }

        return assemblies
            .SelectMany(AssemblyScanning.GetLoadableTypes)
            .Where(t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false }
                        && typeof(IDomainEvent).IsAssignableFrom(t))
            .Distinct()
            .OrderBy(t => t.FullName, StringComparer.Ordinal);
    }

    private static Assembly? Load(AssemblyName name)
    {
        try
        {
            return Assembly.Load(name);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return null;
        }
    }
}
