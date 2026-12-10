using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

public sealed record ParcelRequested : IntegrationEvent
{
    public string Label { get; init; } = "";
}

/// <summary>
/// A consumer on the road the docs give for Wolverine handlers: it changes an aggregate through the repository and
/// Wolverine commits after it returns (<c>AutoApplyTransactions()</c>).
/// </summary>
public sealed class ParcelRequestedConsumer(
    IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<ParcelRequested>> logger,
    IRepository<Parcel, ParcelId> parcels)
    : IntegrationEventConsumerBase<ParcelRequested>(store, logger)
{
    public static readonly ConcurrentDictionary<string, int> Runs = new();

    protected override Task ConsumeAsync(ParcelRequested @event, CancellationToken ct)
    {
        Runs.AddOrUpdate(@event.Label, 1, (_, n) => n + 1);
        parcels.Add(Parcel.Ship(@event.Label));
        return Task.CompletedTask;
    }
}

/// <summary>
/// rereview-runtime N2 (blocker Б2): a consumer under <c>AutoApplyTransactions()</c> marked the event processed before
/// Wolverine's commit; when the commit failed, the retry was skipped as a duplicate and the work was lost without a trace.
/// The mark now goes into Wolverine's transaction (ADR-037).
/// </summary>
public sealed class ConsumerCommitTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>, IAsyncLifetime
{
    private IHost _host = null!;
    private string _db = "";

    public async Task InitializeAsync()
    {
        _db = await postgres.CreateDatabaseAsync("consumer_" + Guid.NewGuid().ToString("N")[..8]);
        var db = _db;
        _host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Production)
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.UseKotoInProcessMessaging(typeof(ParcelShippedHandler).Assembly);
                opts.Policies.AutoApplyTransactions();
                opts.PublishMessage<ParcelRequested>().ToLocalQueue("parcel-requests");
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(db));
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(db);
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ShipParcelCommandHandler).Assembly);
            })
            .StartAsync();

        await using var scope = _host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ParcelDb>().Database;
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();

        // The COMMIT of the first parcel labelled boom-* fails once: a deferred constraint trigger fires at COMMIT.
        await database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE fail_once;
            CREATE FUNCTION fail_commit() RETURNS trigger AS $$
            BEGIN
                IF NEW."Label" LIKE 'boom%' AND nextval('fail_once') = 1 THEN RAISE EXCEPTION 'deferred boom at COMMIT'; END IF;
                RETURN NEW;
            END $$ LANGUAGE plpgsql;
            CREATE CONSTRAINT TRIGGER parcels_fail AFTER INSERT ON "Parcels" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION fail_commit();
            """);
    }

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task A_consumer_whose_commit_fails_is_processed_again_by_the_retry()
    {
        var label = "boom-" + Guid.NewGuid().ToString("N");

        await _host.MessageBus().PublishAsync(new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });

        (await EventuallyAsync(() => OutboxHost.CountParcelsAsync(_db, label), 1)).Should().Be(1);
        ParcelRequestedConsumer.Runs[label].Should().Be(2);
        (await CompletedAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_consumer_that_commits_is_marked_processed_with_its_work()
    {
        var label = "ok-" + Guid.NewGuid().ToString("N");
        var @event = new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch };

        await _host.MessageBus().PublishAsync(@event);
        (await EventuallyAsync(() => OutboxHost.CountParcelsAsync(_db, label), 1)).Should().Be(1);

        // A redelivered copy (a new envelope) is skipped as a duplicate.
        await _host.MessageBus().PublishAsync(@event);
        await Task.Delay(1500);
        ParcelRequestedConsumer.Runs[label].Should().Be(1);
        (await OutboxHost.CountParcelsAsync(_db, label)).Should().Be(1);
    }

    // Each test runs on its own database: one completed row is the one event.
    private async Task<long> CompletedAsync()
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM koto.consumed_messages WHERE consumer = $1 AND completed_at IS NOT NULL", connection);
        command.Parameters.AddWithValue(typeof(ParcelRequestedConsumer).FullName!);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> EventuallyAsync(Func<Task<long>> read, long expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        long value;
        while ((value = await read()) != expected && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        return value;
    }
}
