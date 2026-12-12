using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Every domain event has a handler or says it has none (ADR-040): an event an author meant to react to and forgot is
/// otherwise a rule that silently never runs. The events checked are the concrete <see cref="IDomainEvent"/> types of
/// the domain (<see cref="KotoApplicationAssemblies.DomainAssemblies"/>); an event marked <see cref="NoHandlerAttribute"/>
/// (on itself or on a base type) must have no handler, the others at least one. The dispatcher looks handlers up by the
/// exact type of the event, so a handler of an abstract event type, of an interface, or of an event that other events
/// derive from is refused too: it would not run for them.
/// </summary>
internal sealed class DomainEventHandlersCheck(KotoApplicationSettings settings) : IKotoStartupCheck
{
    public IEnumerable<string> FindProblems(KotoStartupContext context)
    {
        if (context.Services.GetService<IServiceProviderIsService>() is not { } registered)
            yield break;

        // Generic definitions are kept: a closed Moved<T> derived from a handled event is an event of its own.
        var events = KotoApplicationAssemblies.DomainAssembliesOf(context.Assemblies)
            .SelectMany(AssemblyScanning.GetLoadableTypes)
            .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IDomainEvent).IsAssignableFrom(t))
            .Distinct()
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        foreach (var problem in HandlersThatMissEvents(context, events))
            yield return problem;

        foreach (var eventType in events.Where(t => !t.IsGenericTypeDefinition))
        {
            var handled = registered.IsService(typeof(IDomainEventHandler<>).MakeGenericType(eventType));
            var marked = eventType.IsDefined(typeof(NoHandlerAttribute), inherit: true);
            if (!handled && !marked)
            {
                yield return
                    $"domain event {eventType.FullName} has no handler, so the rule it stands for would never run. Add an " +
                    $"IDomainEventHandler<{eventType.Name}> in an assembly passed to AddKotoApplication, or mark the event " +
                    "[NoHandler] if nothing in the service reacts to it.";
            }
            else if (handled && marked)
            {
                yield return eventType.IsDefined(typeof(NoHandlerAttribute), inherit: false)
                    ? $"domain event {eventType.FullName} is marked [NoHandler] but has a handler: remove the mark."
                    : $"domain event {eventType.FullName} inherits [NoHandler] from {MarkedBase(eventType)} but has a handler: " +
                      "derive it from DomainEvent directly.";
            }
        }
    }

    private IEnumerable<string> HandlersThatMissEvents(KotoStartupContext context, IReadOnlyList<Type> events) =>
        from pair in ScannedHandlers(context).Concat(RegisteredHandlers()).Distinct()
        orderby pair.Handler.FullName, pair.Event.FullName
        let problem = Missed(pair.Handler, pair.Event, events)
        where problem is not null
        select problem;

    private static IEnumerable<(Type Handler, Type Event)> ScannedHandlers(KotoStartupContext context) =>
        from handler in context.Assemblies.SelectMany(AssemblyScanning.GetLoadableTypes)
        where handler is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false }
        from contract in handler.GetInterfaces()
        where contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>)
        select (handler, contract.GetGenericArguments()[0]);

    // Registered by hand, in whatever assembly. A factory registration does not say its type and is not seen.
    private IEnumerable<(Type Handler, Type Event)> RegisteredHandlers() =>
        from registration in settings.Services ?? Enumerable.Empty<ServiceDescriptor>()
        where !registration.IsKeyedService
              && registration.ServiceType.IsConstructedGenericType
              && registration.ServiceType.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>)
        let handler = registration.ImplementationType ?? registration.ImplementationInstance?.GetType()
        where handler is not null
        select (handler, registration.ServiceType.GetGenericArguments()[0]);

    private static string? Missed(Type handler, Type handled, IReadOnlyList<Type> events)
    {
        var handles = $"{ServiceGraph.Name(handler)} handles {ServiceGraph.Name(handled)}";
        if (handled.IsInterface || handled.IsAbstract)
        {
            return $"{handles}, {(handled.IsInterface ? "an interface" : "an abstract event")}: " +
                   "Koto finds the handlers of an event by its exact type, so this one would never run: handle each concrete event " +
                   "with its own IDomainEventHandler<TEvent>.";
        }

        var derived = events.Where(t => t != handled && DerivesFrom(t, handled)).Select(ServiceGraph.Name).ToArray();
        if (derived.Length == 0)
            return null;

        var name = handled.Name.Split('`')[0];
        return $"{handles}, and {string.Join(", ", derived)} {(derived.Length == 1 ? "derives" : "derive")} from it: " +
               "Koto finds the handlers of an event by its exact type, so this one never runs for " +
               $"{(derived.Length == 1 ? "it" : "them")}: make {name} abstract (if {name} is raised itself, give both an " +
               "abstract base instead) and handle each concrete event with its own IDomainEventHandler<TEvent>; code they " +
               "share goes into a service they call.";
    }

    private static bool DerivesFrom(Type type, Type handled)
    {
        if (handled.IsAssignableFrom(type))
            return true;
        if (!type.IsGenericTypeDefinition || !handled.IsConstructedGenericType)
            return false;

        // Moved<TUnit>'s base is Moved<TUnit>, not Moved<int>: it can be closed into an event derived from Moved<int>.
        var definition = handled.GetGenericTypeDefinition();
        for (var basis = type.BaseType; basis is not null; basis = basis.BaseType)
        {
            if (basis.IsGenericType && basis.GetGenericTypeDefinition() == definition
                && basis.GetGenericArguments().Zip(handled.GetGenericArguments()).All(a => a.First.IsGenericParameter || a.First == a.Second))
            {
                return true;
            }
        }

        return false;
    }

    private static string? MarkedBase(Type eventType)
    {
        for (var type = eventType.BaseType; type is not null; type = type.BaseType)
        {
            if (type.IsDefined(typeof(NoHandlerAttribute), inherit: false))
                return type.FullName;
        }

        return null;
    }
}
