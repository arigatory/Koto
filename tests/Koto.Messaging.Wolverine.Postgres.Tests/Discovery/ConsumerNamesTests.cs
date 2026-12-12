using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Parcels;
using Wolverine;
using Wolverine.Runtime.Handlers;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Discovery;

/// <summary>
/// probe4-consumer 5: a consumer without the <c>Consumer</c> suffix was not found by Wolverine, and the event was
/// silently not handled. A class derived from a Koto consumer base is a Wolverine handler whatever its name.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class ConsumerNamesTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    [Fact]
    public async Task A_consumer_without_the_suffix_is_found_and_handles_its_event()
    {
        var db = await postgres.CreateDatabaseAsync("names_" + Guid.NewGuid().ToString("N")[..8]);
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(ParcelRequestedConsumer).Assembly);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(db));
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ParcelRequestedConsumer).Assembly);
            })
            .StartAsync();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ParcelDb>().Database;
            await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
        }

        host.Services.GetRequiredService<HandlerGraph>().Chains
            .Should().Contain(chain => chain.MessageType == typeof(ParcelGifted));

        var label = "gift-" + Guid.NewGuid().ToString("N");
        await host.Services.GetRequiredService<IMessageBus>()
            .PublishAsync(new ParcelGifted { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await OutboxHost.CountParcelsAsync(db, label) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        await host.StopAsync();
    }
}
