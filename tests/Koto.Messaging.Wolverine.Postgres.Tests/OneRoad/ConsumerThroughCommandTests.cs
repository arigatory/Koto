using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Parcels;
using Wolverine;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.OneRoad;

/// <summary>
/// ADR-042, review3-runtime 3–6: a consumer turns its event into a command, and the mark "consumed" commits in the
/// transaction of that command. Wolverine never commits: its handlers take no storage and do not see Koto's handlers.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class ConsumerThroughCommandTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private sealed class Warnings : ILoggerProvider
    {
        public ConcurrentQueue<(int EventId, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Warnings owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    owner.Entries.Enqueue((eventId.Id, formatter(state, exception) + " " + exception?.Message));
            }
        }
    }

    private static string Spelled(string connectionString, string host) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Host = host }.ConnectionString;

    /// <summary>A consumer host as the docs show it; the COMMIT of the first parcel labelled boom-* fails once.</summary>
    private async Task<(IHost Host, string Db)> StartAsync(string efHost, string storeHost, Warnings? warnings = null)
    {
        var db = await postgres.CreateDatabaseAsync("consumer_" + Guid.NewGuid().ToString("N")[..8]);
        var host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Production)
            .ConfigureLogging(logging =>
            {
                if (warnings is not null)
                    logging.AddProvider(warnings);
            })
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(ParcelRequestedConsumer).Assembly);
                opts.PublishMessage<ParcelRequested>().ToLocalQueue("parcel-requests");
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(Spelled(db, efHost)));
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(Spelled(db, storeHost));
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ParcelRequestedConsumer).Assembly);
            })
            .StartAsync();

        await using var scope = host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ParcelDb>().Database;
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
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
        return (host, db);
    }

    // rereview-runtime N2, review3-runtime 1 and 3: the mark was written before the commit (Marten, or one database
    // under two spellings), so a commit that failed lost the work. Now the mark is in the command's transaction.
    [Theory]
    [InlineData("localhost", "localhost")]
    [InlineData("localhost", "127.0.0.1")]
    public async Task A_consumer_whose_command_fails_to_commit_is_processed_again_and_once(string efHost, string storeHost)
    {
        var (host, db) = await StartAsync(efHost, storeHost);
        using var _ = host;
        var label = "boom-" + Guid.NewGuid().ToString("N");

        var tracked = await PublishAndWaitAsync(
            host, new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch }, attemptsMayFail: true);

        tracked.MessageSucceeded.MessagesOf<ParcelRequested>().Should().ContainSingle("the retry succeeded");
        RequestParcelCommandHandler.Runs[label].Should().Be(2, "the first commit failed, Wolverine's retry ran the command again");
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        (await CompletedAsync(db)).Should().Be(1);
        await host.StopAsync();
    }

    [Fact]
    public async Task A_consumed_event_delivered_again_is_skipped()
    {
        var (host, db) = await StartAsync("localhost", "localhost");
        using var _ = host;
        var label = "ok-" + Guid.NewGuid().ToString("N");
        var @event = new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch };
        var bus = host.Services.GetRequiredService<IMessageBus>();

        await bus.PublishAsync(@event);
        (await EventuallyAsync(() => OutboxHost.CountParcelsAsync(db, label), 1)).Should().Be(1);
        // The second copy is handled to the end before the checks: whatever it would do has been done.
        (await PublishAndWaitAsync(host, @event)).MessageSucceeded.MessagesOf<ParcelRequested>().Should().ContainSingle();

        RequestParcelCommandHandler.Runs[label].Should().Be(1);
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        await host.StopAsync();
    }

    // A refusal is the command's answer: the event is consumed, not retried into the dead letter queue.
    [Fact]
    public async Task A_refused_command_consumes_the_event_with_a_warning()
    {
        var warnings = new Warnings();
        var (host, db) = await StartAsync("localhost", "localhost", warnings);
        using var _ = host;
        var label = "refuse-" + Guid.NewGuid().ToString("N");

        // A retry would keep the message in Wolverine's hands (and an exception fails the tracked session).
        var tracked = await PublishAndWaitAsync(host, new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });

        tracked.MessageSucceeded.MessagesOf<ParcelRequested>().Should().ContainSingle();
        (await CompletedAsync(db)).Should().Be(1);
        RequestParcelCommandHandler.Runs[label].Should().Be(1);
        warnings.Entries.Should().Contain(e => e.EventId == 2012 && e.Message.Contains("parcels.parcel.rejected"));
        await host.StopAsync();
    }

    // Owner decision 5.2: the message of a consumer commits once, with the command ToCommandAsync returns. A command
    // sent from ToCommandAsync would commit without the mark "consumed", and a retry would commit it again.
    [Fact]
    public async Task A_commit_inside_ToCommandAsync_throws_and_nothing_of_the_message_commits()
    {
        var warnings = new Warnings();
        var (host, db) = await StartAsync("localhost", "localhost", warnings);
        using var _ = host;
        var label = "split-" + Guid.NewGuid().ToString("N");

        await host.Services.GetRequiredService<IMessageBus>()
            .PublishAsync(new ParcelSplit { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!warnings.Entries.Any(e => e.Message.Contains("ToCommandAsync ran", StringComparison.Ordinal)) && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        warnings.Entries.Should().Contain(e => e.Message.Contains($"a unit of work committed while {typeof(SplitAParcel).FullName}.ToCommandAsync ran", StringComparison.Ordinal));
        (await OutboxHost.CountParcelsAsync(db, label + "-first")).Should().Be(0);
        (await OutboxHost.CountParcelsAsync(db, label + "-second")).Should().Be(0);
        await host.StopAsync();
    }

    // review3-runtime 6: Wolverine took Koto's command and query handlers for its own, a second road past the pipeline.
    [Fact]
    public async Task Wolverine_does_not_see_the_handlers_of_koto()
    {
        var (host, _) = await StartAsync("localhost", "localhost");
        using var __ = host;

        var messages = host.Services.GetRequiredService<HandlerGraph>().Chains.Select(c => c.MessageType).ToList();

        messages.Should().Contain(typeof(ParcelRequested));
        messages.Should().NotContain([typeof(ShipParcelCommand), typeof(RequestParcelCommand), typeof(CountParcelsQuery), typeof(ParcelShipped)]);
        await host.StopAsync();
    }

    private static async Task<long> CompletedAsync(string db)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM koto.consumed_messages WHERE consumer = $1 AND completed_at IS NOT NULL", connection);
        command.Parameters.AddWithValue(typeof(ParcelRequestedConsumer).FullName!);
        try
        {
            return (long)(await command.ExecuteScalarAsync())!;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return 0;
        }
    }

    /// <summary>
    /// Publishes and returns once Wolverine is done with everything the publish started: the handler ran, its retries
    /// included, and the message succeeded or went to the dead letters. Nothing of it runs later.
    /// </summary>
    private static Task<ITrackedSession> PublishAndWaitAsync(IHost host, object message, bool attemptsMayFail = false)
    {
        var session = host.TrackActivity().Timeout(TimeSpan.FromSeconds(30));
        if (attemptsMayFail)
            session = session.DoNotAssertOnExceptionsDetected();
        return session.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(message).AsTask()));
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
