using System.Collections.Concurrent;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Koto.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
/// away, and when the command then failed the retry was skipped and the work lost in silence. The same for a second
/// command a wrapper of the dispatcher sends, and for a task that outlived the consumer's command: neither gets the mark.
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

    /// <summary>Counts how the marks "consumed" were written: in a transaction of a command, or after its commit.</summary>
    private sealed class Marks(IProcessedMessageStore inner) : IProcessedMessageStore
    {
        public int InATransaction;
        public int AfterTheCommit;

        public TimeSpan ClaimTimeout => inner.ClaimTimeout;

        public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.TryClaimAsync(consumer, messageId, holder, ct);

        public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.RenewAsync(consumer, messageId, holder, ct);

        public Task<bool> TryCompleteInTransactionAsync(
            string consumer, Guid messageId, Guid holder, System.Data.Common.DbTransaction transaction, CancellationToken ct = default)
        {
            Interlocked.Increment(ref InATransaction);
            return inner.TryCompleteInTransactionAsync(consumer, messageId, holder, transaction, ct);
        }

        public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
        {
            Interlocked.Increment(ref AfterTheCommit);
            return inner.CompleteAsync(consumer, messageId, holder, ct);
        }

        public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.ReleaseAsync(consumer, messageId, holder, ct);
    }

    /// <summary>
    /// A consumer host whose pipeline has a behavior of the service before the transaction, and whose dispatcher is
    /// wrapped by one of the service. The COMMIT of the first parcel labelled race-* loses a serialization race
    /// (SQLSTATE 40001), after everything was written in it.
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
                opts.PublishMessage<ParcelDelayed>().ToLocalQueue("parcel-delays");
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(db));
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(db);
                services.Replace(ServiceDescriptor.Singleton<IProcessedMessageStore>(
                    sp => new Marks(sp.GetRequiredService<PostgresProcessedMessageStore>())));
                services.AddKotoApplication(
                    o => o.AddLoggingBehavior().AddBehavior(typeof(AuditOrders<,>)).AddTransactionBehavior(),
                    typeof(OrderAParcel).Assembly);
                NotesAroundOrders.Wrap(services);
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
        // The mark came with the transactions of the command, the one that lost and the one that won, not after them.
        var marks = (Marks)host.Services.GetRequiredService<IProcessedMessageStore>();
        marks.InATransaction.Should().Be(2);
        marks.AfterTheCommit.Should().Be(0);
        await host.StopAsync();
    }

    // ── One command per message, committed once (the orchestrator's decision on a second command) ──

    // A wrapper of the dispatcher sends a command of its own before the consumer's. Before the fix its commit carried
    // the mark; the consumer's command then failed, the retry was skipped and the order lost.
    [Fact]
    public async Task A_second_command_sent_before_the_consumers_command_throws_and_the_retry_does_the_work()
    {
        var (host, db, problems) = await StartAsync();
        using var _ = host;
        var label = "noted-before-" + Guid.NewGuid().ToString("N");

        var tracked = await PublishAndWaitAsync(
            host, new ParcelOrdered { Label = label, OccurredAt = DateTimeOffset.UnixEpoch }, attemptsMayFail: true);

        using var all = new AssertionScope();
        problems.Entries.Should().Contain(e =>
            e.Contains($"NoteParcelCommand committed while {typeof(OrderAParcel).FullName} was sending its command OrderParcelCommand", StringComparison.Ordinal)
            && e.Contains("One command per message", StringComparison.Ordinal));
        // It wrote nothing: neither its row nor the mark "consumed".
        (await OutboxHost.CountParcelsAsync(db, "note-" + label)).Should().Be(0);
        // So the event was not skipped: the retries ran the command, which failed once and then did the work.
        OrderParcelCommandHandler.Runs.GetValueOrDefault(label).Should().Be(2);
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        (await CompletedAsync(db, typeof(OrderAParcel))).Should().Be(1);
        tracked.MessageSucceeded.MessagesOf<ParcelOrdered>().Should().ContainSingle();
        await host.StopAsync();
    }

    // After the consumer's command: the order and the mark are saved together, the second command is not saved, and
    // the message fails for everyone to see instead of committing twice.
    [Fact]
    public async Task A_second_command_sent_after_the_consumers_command_throws_and_the_order_is_saved_once()
    {
        var (host, db, problems) = await StartAsync();
        using var _ = host;
        var label = "noted-after-" + Guid.NewGuid().ToString("N");

        await PublishAndWaitAsync(host, new ParcelOrdered { Label = label, OccurredAt = DateTimeOffset.UnixEpoch }, attemptsMayFail: true);

        using var all = new AssertionScope();
        problems.Entries.Should().Contain(e =>
            e.Contains($"NoteParcelCommand committed while {typeof(OrderAParcel).FullName} was sending its command OrderParcelCommand", StringComparison.Ordinal));
        (await OutboxHost.CountParcelsAsync(db, "note-" + label)).Should().Be(0);
        OrderParcelCommandHandler.Runs.GetValueOrDefault(label).Should().Be(2, "the order failed once, then was saved; it did not run again");
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1);
        (await CompletedAsync(db, typeof(OrderAParcel))).Should().Be(1);
        await host.StopAsync();
    }

    // ── A task that outlives the consumer's command gets no mark (review of round 5, Б-1) ──

    // The reviewer's probe: the first run of the consumer's command starts a task of the application and fails. While
    // the retry of the message is in the handler, the task writes something of its own, and the retry fails too.
    // Before the fix the task still held the mark of the message: its commit marked the event consumed, the third
    // delivery was skipped and the parcel was never shipped.
    [Theory]
    [InlineData("late-command-")] // the task sends a command of its own
    [InlineData("late-commit-")] // the task commits a unit of work of its own
    public async Task A_task_that_outlives_the_consumers_command_does_not_carry_the_mark_away(string kind)
    {
        var (host, db, problems) = await StartAsync();
        using var _ = host;
        var label = kind + Guid.NewGuid().ToString("N");

        await PublishAndWaitAsync(host, new ParcelDelayed { Label = label, OccurredAt = DateTimeOffset.UnixEpoch }, attemptsMayFail: true);

        using var all = new AssertionScope();
        var late = LateWrites.Of(label);
        late.Outcome.Should().Be("ok", "what the task writes is its own: it is saved, and without a mark");
        (await OutboxHost.CountParcelsAsync(db, "side-" + label)).Should().Be(1);
        late.Runs.Should().Be(3, "the third delivery does the work");
        (await OutboxHost.CountParcelsAsync(db, label)).Should().Be(1, "the work of the message is done once");
        (await CompletedAsync(db, typeof(DelayAParcel))).Should().Be(1);
        var marks = (Marks)host.Services.GetRequiredService<IProcessedMessageStore>();
        marks.InATransaction.Should().Be(1, "only the commit of the consumer's command carried the mark");
        problems.Entries.Should().NotContain(e => e.Contains("its claim is not there", StringComparison.Ordinal));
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
