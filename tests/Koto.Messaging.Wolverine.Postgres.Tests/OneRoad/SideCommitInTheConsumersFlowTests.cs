using System.Collections.Concurrent;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Koto.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Parcels;
using Wolverine;
using Wolverine.Tracking;

namespace Koto.Messaging.Wolverine.Postgres.Tests.OneRoad;

/// <summary>
/// review5-runtime 1 (owner's finding 1 of round 5): the mark "consumed" goes only into the transaction of an attempt
/// of the consumer's command. Any other commit of a unit of work in the consumer's flow throws: before the fix a
/// behavior of the service that committed in a scope of its own, before <c>TransactionBehavior</c>, carried the mark
/// away, and when the command then failed the retry was skipped and the work lost in silence.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class SideCommitInTheConsumersFlowTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private sealed class Problems : ILoggerProvider
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Problems owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    owner.Entries.Enqueue(formatter(state, exception) + " " + exception?.Message);
            }
        }
    }

    /// <summary>
    /// A consumer host whose pipeline has a behavior of the service before the transaction. The COMMIT of the first
    /// parcel labelled race-* loses a serialization race (SQLSTATE 40001), after everything was written in it.
    /// </summary>
    private async Task<(IHost Host, string Db, Problems Problems)> StartAsync()
    {
        var problems = new Problems();
        var db = await postgres.CreateDatabaseAsync("sidecommit_" + Guid.NewGuid().ToString("N")[..8]);
        var host = await Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Production)
            .ConfigureLogging(logging => logging.AddProvider(problems))
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(OrderAParcel).Assembly);
                opts.PublishMessage<ParcelOrdered>().ToLocalQueue("parcel-orders");
                opts.PublishMessage<ParcelRequested>().ToLocalQueue("parcel-requests");
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(db));
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(db);
                services.AddKotoApplication(
                    o => o.AddLoggingBehavior().AddBehavior(typeof(AuditOrders<,>)).AddTransactionBehavior(),
                    typeof(OrderAParcel).Assembly);
            })
            .StartAsync();

        await using var scope = host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ParcelDb>().Database;
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
        await database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE race_once;
            CREATE FUNCTION lose_the_race() RETURNS trigger AS $$
            BEGIN
                IF NEW."Label" LIKE 'race%' AND nextval('race_once') = 1 THEN
                    RAISE EXCEPTION 'could not serialize access' USING ERRCODE = '40001';
                END IF;
                RETURN NEW;
            END $$ LANGUAGE plpgsql;
            CREATE CONSTRAINT TRIGGER parcels_race AFTER INSERT ON "Parcels" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION lose_the_race();
            """);
        return (host, db, problems);
    }

    // The probe new5/N5 BehaviorProbes: AddLoggingBehavior().AddBehavior(audit).AddTransactionBehavior(), the audit
    // commits in a scope of its own, the consumer's command fails once.
    [Fact]
    public async Task A_behavior_that_commits_before_the_commands_transaction_throws_and_the_retry_does_the_work()
    {
        var (host, db, problems) = await StartAsync();
        using var _ = host;
        var label = "ordered-" + Guid.NewGuid().ToString("N");

        var tracked = await PublishAndWaitAsync(
            host, new ParcelOrdered { Label = label, OccurredAt = DateTimeOffset.UnixEpoch }, attemptsMayFail: true);

        using var all = new AssertionScope();
        // The side commit threw, and the text says what happened and what to do.
        problems.Entries.Should().Contain(e =>
            e.Contains($"a unit of work in this flow committed while {typeof(OrderAParcel).FullName} was sending its command", StringComparison.Ordinal)
            && e.Contains("One unit of work per message", StringComparison.Ordinal));
        // It wrote nothing: neither its row nor the mark "consumed".
        (await OutboxHost.CountParcelsAsync(db, "audit-" + label)).Should().Be(0);
        // So the event was not skipped: the retries ran the command, which failed once and then did the work.
        OrderParcelCommandHandler.Runs.GetValueOrDefault(label).Should().Be(2);
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        (await CompletedAsync(db, typeof(OrderAParcel))).Should().Be(1);
        tracked.MessageSucceeded.MessagesOf<ParcelOrdered>().Should().ContainSingle();
        await host.StopAsync();
    }

    // The mark rides with the attempt that commits: the first attempt wrote it and lost the race at COMMIT, the repeat
    // of the command (TransactionBehavior, the same message) wrote it again and committed with it.
    [Fact]
    public async Task A_command_that_loses_a_race_at_commit_is_repeated_and_its_mark_commits_with_the_attempt_that_wins()
    {
        var (host, db, _) = await StartAsync();
        using var __ = host;
        var label = "race-" + Guid.NewGuid().ToString("N");

        // No exception reaches Wolverine: the tracked session fails on one.
        var tracked = await PublishAndWaitAsync(host, new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });

        tracked.MessageSucceeded.MessagesOf<ParcelRequested>().Should().ContainSingle();
        RequestParcelCommandHandler.Runs[label].Should().Be(2, "the first attempt lost the race at COMMIT and the command ran again");
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        (await CompletedAsync(db, typeof(ParcelRequestedConsumer))).Should().Be(1);
        await host.StopAsync();
    }

    private static async Task<long> CompletedAsync(string db, Type consumer)
    {
        await using var connection = new NpgsqlConnection(db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM koto.consumed_messages WHERE consumer = $1 AND completed_at IS NOT NULL", connection);
        command.Parameters.AddWithValue(consumer.FullName!);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Publishes and returns once Wolverine is done with everything the publish started, retries included.</summary>
    private static Task<ITrackedSession> PublishAndWaitAsync(IHost host, object message, bool attemptsMayFail = false)
    {
        var session = host.TrackActivity().Timeout(TimeSpan.FromSeconds(30));
        if (attemptsMayFail)
            session = session.DoNotAssertOnExceptionsDetected();
        return session.ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(message).AsTask()));
    }
}
