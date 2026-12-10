using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace Koto.Infrastructure.EFCore.Consistency;

/// <summary>
/// The domain event road for a Wolverine handler whose transaction Wolverine commits (<c>AutoApplyTransactions()</c>,
/// <c>[Transactional]</c>) instead of <see cref="EfCoreUnitOfWork{TContext}"/>. Wolverine calls it for the
/// <see cref="KotoDbContext"/> it commits: it puts the pending domain events of the tracked aggregates into the handler's
/// outbox and clears them. When <see cref="EfCoreUnitOfWork{TContext}"/> is committing, the unit of work has already
/// put the events into the outbox and the scraper does nothing, so each event is published once (ADR-030). Integration
/// events handed to <c>IIntegrationEventPublisher</c> in such a handler are sent with the same commit. Events marked
/// <see cref="NotPublishedAttribute"/> are not published.
/// </summary>
internal sealed class KotoDomainEventScraper : IDomainEventScraper
{
    private static readonly ConcurrentDictionary<Type, bool> NotPublishedTypes = new();
    private static readonly ConditionalWeakTable<IServiceProvider, object> Registered = new();

    public async Task ScrapeEvents(DbContext dbContext, MessageContext bus)
    {
        if (dbContext is not KotoDbContext context || context.DomainEventsAreTaken)
            return;

        var holders = context.ChangeTracker
            .Entries<IHasDomainEvents>()
            .Select(e => e.Entity)
            .Where(h => h.DomainEvents.Count > 0)
            .ToList();

        foreach (var domainEvent in holders.SelectMany(h => h.DomainEvents).ToList())
        {
            if (!NotPublishedTypes.GetOrAdd(domainEvent.GetType(), t => t.IsDefined(typeof(NotPublishedAttribute), inherit: false)))
                await bus.PublishAsync(domainEvent).ConfigureAwait(false);
        }

        foreach (var holder in holders)
            holder.ClearDomainEvents();

        // Integration events the handler handed to IIntegrationEventPublisher leave with this commit too.
        foreach (var integrationEvent in context.PendingIntegrationEvents)
            await bus.PublishAsync(integrationEvent).ConfigureAwait(false);
        context.PendingIntegrationEvents.Clear();
    }

    /// <summary>Whether this scraper is registered in <paramref name="services"/> (cached per provider).</summary>
    public static bool IsRegistered(IServiceProvider? services) =>
        services is not null
        && (bool)Registered.GetValue(services, sp => sp.GetServices<IDomainEventScraper>().Any(s => s is KotoDomainEventScraper));
}
