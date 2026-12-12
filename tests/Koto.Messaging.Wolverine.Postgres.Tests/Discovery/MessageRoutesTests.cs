using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using MessagingMistakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Discovery;

/// <summary>
/// Owner decision 4 (round 4): an integration event without a route — no consumer, no Kafka topic — was dropped
/// without an error when published. Every integration event in the scanned assemblies has a route, or the start stops.
/// (The second line, for an assembly nobody scanned, is the unit of work: it sends instead of publishing.)
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class MessageRoutesTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private async Task<Func<Task>> StartAsync(Action<WolverineOptions> wolverine, Action<IServiceCollection>? services = null)
    {
        var db = await postgres.CreateDatabaseAsync("routes_" + Guid.NewGuid().ToString("N")[..8]);
        var builder = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                wolverine(opts);
            })
            .ConfigureServices(s =>
            {
                s.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
                services?.Invoke(s);
            });
        return async () =>
        {
            using var host = builder.Build();
            await host.StartAsync();
            await host.StopAsync();
        };
    }

    [Fact]
    public async Task An_integration_event_of_a_wolverine_assembly_without_a_route_stops_the_start()
    {
        var start = await StartAsync(
            opts => opts.UseKotoInProcessMessaging(typeof(NobodyListens).Assembly),
            services => services.AddKotoApplication(o => o.ValidateHandlers = false));

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("MessagingMistakes.NobodyListens").And.Contain("no route")
            .And.Contain("IntegrationEventConsumerBase<NobodyListens>").And.Contain("PublishIntegrationEvents");
    }

    [Fact]
    public async Task An_integration_event_of_an_application_assembly_without_a_route_stops_the_start()
    {
        var start = await StartAsync(
            opts => opts.UseKotoInProcessMessaging(),
            services => services.AddKotoApplication(o => o.ValidateHandlers = false, typeof(NobodyListens).Assembly));

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("MessagingMistakes.NobodyListens");
    }

    [Fact]
    public async Task A_consumer_wolverine_cannot_see_stops_the_start()
    {
        var start = await StartAsync(
            opts => opts.UseKotoInProcessMessaging(typeof(NobodyListens).Assembly),
            services => services.AddKotoApplication(o => o.ValidateHandlers = false));

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("MessagingMistakes.HiddenConsumer").And.Contain("public");
    }

    [Fact]
    public async Task A_service_whose_integration_events_all_have_a_route_starts()
    {
        var start = await StartAsync(
            opts => opts.UseKotoInProcessMessaging(typeof(Parcels.ParcelRequestedConsumer).Assembly),
            services => services.AddKotoApplication(o => o.ValidateHandlers = false, typeof(Parcels.ParcelRequestedConsumer).Assembly));

        await start.Should().NotThrowAsync();
    }
}
