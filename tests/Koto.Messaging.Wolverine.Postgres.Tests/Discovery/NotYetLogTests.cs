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

namespace Koto.Messaging.Wolverine.Postgres.Tests.Discovery;

/// <summary>
/// probe4-consumer 4 and 5: "too early" — routine when a service listens to several topics — was logged by Wolverine as
/// an Error with a stack trace on every attempt, next to the command's own lines. Now the consumer logs its attempts:
/// "not answered yet" at Warning without a stack, an exception once at Error.
/// </summary>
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
        var deadline = DateTime.UtcNow.AddSeconds(10);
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
}
