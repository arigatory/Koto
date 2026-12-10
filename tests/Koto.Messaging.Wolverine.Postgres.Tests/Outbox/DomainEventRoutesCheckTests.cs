using AwesomeAssertions;
using Wolverine.EntityFrameworkCore;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

/// <summary>
/// Probe-b I4 of the 2026-12 review: a domain event with nowhere to go (a translator named against the convention, a
/// forgotten handler) must stop the start instead of being dropped with an informational log line.
/// </summary>
public sealed class DomainEventRoutesCheckTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private async Task<Exception?> StartAsync(Action<global::Wolverine.WolverineOptions> configure)
    {
        var database = await postgres.CreateDatabaseAsync("check_" + Guid.NewGuid().ToString("N")[..8]);
        return await Record.ExceptionAsync(async () =>
        {
            using var host = await OutboxHost.StartAsync(database, configure);
            await host.StopAsync();
        });
    }

    [Fact]
    public async Task A_domain_event_without_a_handler_stops_the_start()
    {
        var failure = await StartAsync(opts => opts.Discovery.CustomizeHandlerDiscovery(types => types.Excludes.WithCondition(
            "no handlers of ParcelShipped",
            t => t == typeof(ParcelShippedHandler) || t == typeof(ParcelShippedTranslator))));

        failure.Should().NotBeNull();
        failure!.ToString().Should().Contain(typeof(ParcelShipped).FullName).And.Contain("[NotPublished]");
    }

    [Fact]
    public async Task A_handled_event_marked_NotPublished_stops_the_start()
    {
        var failure = await StartAsync(opts => opts.Discovery.IncludeType(typeof(ParcelWeighedAuditor)));

        failure.Should().NotBeNull();
        failure!.ToString().Should().Contain(typeof(ParcelWeighed).FullName).And.Contain("Remove the mark");
    }

    [Fact]
    public async Task Wolverine_scraping_switched_on_again_stops_the_start()
    {
        var failure = await StartAsync(opts =>
            opts.PublishDomainEventsFromEntityFrameworkCore<IHasDomainEvents, IDomainEvent>(e => e.DomainEvents));

        failure.Should().NotBeNull();
        failure!.ToString().Should().Contain("PublishDomainEventsFromEntityFrameworkCore");
    }

    // Only Wolverine's own scraping is the second road; another scraper (e.g. a Koto marker that claims the events)
    // must not stop the start.
    [Fact]
    public async Task A_scraper_that_is_not_Wolverines_domain_event_scraping_does_not_stop_the_start()
    {
        (await StartAsync(opts => opts.Services.AddSingleton<IDomainEventScraper, ClaimingScraper>())).Should().BeNull();
    }

    private sealed class ClaimingScraper : IDomainEventScraper
    {
        public Task ScrapeEvents(Microsoft.EntityFrameworkCore.DbContext dbContext, global::Wolverine.Runtime.MessageContext bus) =>
            Task.CompletedTask;
    }

    // Runtime N7 of the 2026-12 re-review: Ledger (event-sourced) lives beside Parcel (EF Core); its events stay in
    // its stream and have no handler.
    [Fact]
    public async Task Events_of_an_event_sourced_aggregate_need_no_handler()
    {
        typeof(Ledger).Assembly.Should().BeSameAs(typeof(Parcel).Assembly);

        (await StartAsync(_ => { })).Should().BeNull();
    }

    [Fact]
    public async Task A_service_whose_events_all_have_somewhere_to_go_starts()
    {
        (await StartAsync(_ => { })).Should().BeNull();
    }
}
