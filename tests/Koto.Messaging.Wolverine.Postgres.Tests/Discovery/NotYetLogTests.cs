using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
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

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Discovery;

/// <summary>
/// probe4-consumer 4 and 5: "too early" — routine when a service listens to several topics — was logged by Wolverine as
/// an Error with a stack trace on every attempt, next to the command's own lines. Now the consumer logs its attempts:
/// "not answered yet" at Warning without a stack, an exception once at Error.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class NotYetLogTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private sealed class Log : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Category, string Message, Exception? Exception)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Log owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                    owner.Entries.Enqueue((logLevel, category, formatter(state, exception), exception));
            }
        }
    }

    private async Task<(IHost Host, Log Log, string Db)> StartAsync()
    {
        var db = await postgres.CreateDatabaseAsync("notyet_" + Guid.NewGuid().ToString("N")[..8]);
        var log = new Log();
        var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().AddProvider(log).SetMinimumLevel(LogLevel.Information))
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
                services.AddKotoApplication(o => o.AddLoggingBehavior().AddTransactionBehavior(), typeof(ParcelRequestedConsumer).Assembly);
            })
            .StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ParcelDb>().Database;
        await ((IRelationalDatabaseCreator)database.GetService<IRelationalDatabaseCreator>()).CreateTablesAsync();
        return (host, log, db);
    }

    [Fact]
    public async Task Too_early_is_a_warning_without_a_stack_and_never_an_error()
    {
        var (host, log, _) = await StartAsync();
        using var _ = host;
        var label = "refuse-" + Guid.NewGuid().ToString("N");

        await host.Services.GetRequiredService<IMessageBus>()
            .PublishAsync(new ParcelAwaited { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });
        var deadline = DateTime.UtcNow.AddSeconds(60); // the loop ends as soon as the condition holds: the budget is for a slow machine
        while (RequestParcelCommandHandler.Runs.GetValueOrDefault(label) < 3 && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        await host.StopAsync();

        RequestParcelCommandHandler.Runs[label].Should().BeGreaterThanOrEqualTo(3, "too early is retried");
        var mine = log.Entries.Where(e => e.Message.Contains(label, StringComparison.Ordinal)
                                          || e.Message.Contains(nameof(ParcelAwaited), StringComparison.Ordinal)).ToList();
        mine.Should().NotContain(e => e.Level >= LogLevel.Error);
        mine.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("not answered yet", StringComparison.Ordinal))
            .Should().HaveCountGreaterThanOrEqualTo(3).And.OnlyContain(e => e.Exception == null);
    }

    // Owner decision C11: a commit that fails in the database was written at Error twice by Koto, by LoggingBehavior and
    // by the consumer. With LoggingBehavior in the pipeline the consumer leaves the exception to it: one Error line of
    // Koto per failed attempt. (EF Core's own line for a database error other than a lost race stays, see its README.)
    [Fact]
    public async Task A_failed_commit_of_the_consumers_command_is_one_error_of_koto_per_attempt()
    {
        var (host, log, db) = await StartAsync();
        using var _ = host;
        await using (var connection = new Npgsql.NpgsqlConnection(db))
        {
            await connection.OpenAsync();
            await using var trigger = new Npgsql.NpgsqlCommand(
                """
                CREATE FUNCTION refuse_broken_parcels() RETURNS trigger AS $$
                BEGIN
                  IF NEW."Label" LIKE 'break-%' THEN RAISE EXCEPTION 'the parcel is broken'; END IF;
                  RETURN NEW;
                END $$ LANGUAGE plpgsql;
                CREATE TRIGGER refuse_broken_parcels BEFORE INSERT ON "Parcels"
                  FOR EACH ROW EXECUTE FUNCTION refuse_broken_parcels();
                """, connection);
            await trigger.ExecuteNonQueryAsync();
        }

        var label = "break-" + Guid.NewGuid().ToString("N");
        await host.Services.GetRequiredService<IMessageBus>()
            .PublishAsync(new ParcelRequested { Label = label, OccurredAt = DateTimeOffset.UnixEpoch });
        var deadline = DateTime.UtcNow.AddSeconds(60); // the loop ends as soon as the condition holds: the budget is for a slow machine
        while (RequestParcelCommandHandler.Runs.GetValueOrDefault(label) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        await host.StopAsync();

        var attempts = RequestParcelCommandHandler.Runs[label];
        attempts.Should().BeGreaterThanOrEqualTo(2, "a failed commit is retried");
        var koto = log.Entries.Where(e => e.Level >= LogLevel.Error && e.Category.StartsWith("Koto.", StringComparison.Ordinal)).ToList();
        koto.Where(e => e.Category.Contains("IntegrationEventConsumerBase", StringComparison.Ordinal)).Should().BeEmpty();
        koto.Where(e => e.Category.Contains("LoggingBehavior", StringComparison.Ordinal) && e.Message.Contains(nameof(RequestParcelCommand), StringComparison.Ordinal))
            .Should().HaveCountGreaterThanOrEqualTo(attempts - 1).And.OnlyContain(e => e.Exception != null);
    }
}
