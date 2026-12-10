using System.Reflection;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace Koto.Messaging.Wolverine.Postgres;

/// <summary>
/// Startup check of the outbox (ADR-030), run once the host has started:
/// <list type="bullet">
///   <item>every domain event an EF Core aggregate of the service can raise has somewhere to go — a handler or a
///   translator — unless it is marked <see cref="NotPublishedAttribute"/>; Wolverine would otherwise drop it with an
///   informational "No routes" line;</item>
///   <item>an event marked <see cref="NotPublishedAttribute"/> has no handler (the mark would hide it from the handler);</item>
///   <item>Wolverine's own domain event scraping is off: <c>EfCoreUnitOfWork</c> already publishes the events, and
///   scraping on top of it delivered every event twice.</item>
/// </list>
/// The events checked are the concrete <see cref="IDomainEvent"/> types in the assemblies of the aggregates
/// (<see cref="IHasDomainEvents"/>) mapped by the service's DbContexts, except the events that only event-sourced
/// aggregates (<see cref="IEventSourcedAggregate"/>) of those assemblies create: they stay in their stream.
/// </summary>
internal sealed class DomainEventRoutesCheck(IServiceProvider services, IServiceCollection registrations)
    : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var problems = new List<string>();

        // Wolverine registers PublishDomainEventsFromEntityFrameworkCore as an instance of DomainEventScraper<,>; other
        // scrapers (Wolverine's OutgoingDomainEventsScraper, Koto's own markers) are not the double road.
        if (registrations.Any(d => d.ServiceType == typeof(IDomainEventScraper)
                && (d.ImplementationType ?? d.ImplementationInstance?.GetType()) is { IsGenericType: true } scraper
                && scraper.GetGenericTypeDefinition() == typeof(DomainEventScraper<,>)))
        {
            problems.Add(
                "Wolverine's domain event scraping (PublishDomainEventsFromEntityFrameworkCore) is switched on. " +
                "IUnitOfWork.CommitAsync already puts domain events into the outbox, so every event would be delivered twice: " +
                "remove the PublishDomainEventsFromEntityFrameworkCore call.");
        }

        var runtime = services.GetRequiredService<IWolverineRuntime>();
        foreach (var eventType in DomainEventTypes())
        {
            var routed = runtime.RoutingFor(eventType).Routes.Length > 0;
            var notPublished = eventType.IsDefined(typeof(NotPublishedAttribute), inherit: false);
            if (!routed && !notPublished)
            {
                problems.Add(
                    $"Domain event {eventType.FullName} has no handler, so it would be dropped without a word. Add a handler " +
                    "(a class named *Handler, or a DomainEventTranslator for an integration event) in an assembly passed " +
                    "to UseKotoInProcessMessaging / UseKotoKafka, or mark the event [NotPublished] if nobody reacts to it.");
            }
            else if (routed && notPublished)
            {
                problems.Add(
                    $"Domain event {eventType.FullName} is marked [NotPublished] but has a handler that would never run. " +
                    "Remove the mark.");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Koto outbox check failed:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => "- " + p)));
        }

        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private IEnumerable<Type> DomainEventTypes()
    {
        var contextTypes = registrations
            .Select(d => d.ServiceType)
            .Where(t => !t.IsAbstract && typeof(DbContext).IsAssignableFrom(t))
            .Distinct()
            .ToList();

        var assemblies = new HashSet<Assembly>();
        var mapped = new HashSet<Type>();
        using (var scope = services.CreateScope())
        {
            foreach (var contextType in contextTypes)
            {
                var context = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
                foreach (var entity in context.Model.GetEntityTypes())
                {
                    if (typeof(IHasDomainEvents).IsAssignableFrom(entity.ClrType))
                    {
                        assemblies.Add(entity.ClrType.Assembly);
                        mapped.Add(entity.ClrType);
                    }
                }
            }
        }

        var types = assemblies.SelectMany(LoadableTypes).ToList();

        // Runtime N7 of the 2026-12 re-review: an event-sourced aggregate (Marten) keeps its events in its stream; they
        // are not published and need no handler. An event only such aggregates create is skipped; an event an EF Core
        // aggregate creates too is checked.
        var publishedByEfCore = mapped.SelectMany(RaisedEvents.By).ToHashSet();
        var streamOnly = types
            .Where(t => !t.IsAbstract && typeof(IEventSourcedAggregate).IsAssignableFrom(t))
            .SelectMany(RaisedEvents.By)
            .Where(e => !publishedByEfCore.Contains(e))
            .ToHashSet();

        return types
            .Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }
                        && typeof(IDomainEvent).IsAssignableFrom(t)
                        && !streamOnly.Contains(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);
    }

    private static IEnumerable<Type> LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
    }
}
