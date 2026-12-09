using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace Koto.Infrastructure.EFCore.Consistency;

/// <summary>
/// Runs with Wolverine's domain event scrapers before Wolverine saves a <see cref="KotoDbContext"/>. When a scraper
/// for <see cref="IHasDomainEvents"/> is configured (<c>UseKotoDurableOutbox</c>), the pending events have just been
/// enqueued, so the save may clear them. Without such a scraper it says nothing and the save refuses to lose them.
/// </summary>
internal sealed class DomainEventsTakenByWolverine(IServiceProvider services) : IDomainEventScraper
{
    private bool? _aggregateEventsAreScraped;

    public Task ScrapeEvents(DbContext dbContext, MessageContext bus)
    {
        if (dbContext is KotoDbContext context && AggregateEventsAreScraped())
            context.DomainEventsTaken();
        return Task.CompletedTask;
    }

    private bool AggregateEventsAreScraped() => _aggregateEventsAreScraped ??= AreScraped(services);

    /// <summary>Whether Wolverine is configured to scrape the domain events of Koto aggregates in <paramref name="services"/>.</summary>
    public static bool AreScraped(IServiceProvider? services) =>
        services?.GetServices<IDomainEventScraper>().Any(scraper =>
            scraper.GetType() is { IsGenericType: true } type
            && type.GetGenericTypeDefinition() == typeof(DomainEventScraper<,>)
            && type.GetGenericArguments()[0].IsAssignableFrom(typeof(IHasDomainEvents))) == true;
}
