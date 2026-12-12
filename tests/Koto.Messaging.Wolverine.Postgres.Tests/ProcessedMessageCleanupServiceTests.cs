using AwesomeAssertions;
using Koto.Messaging.Wolverine.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests;

// probe-b M3: a normal stop printed "fail: BackgroundService failed … OperationCanceledException".
[Collection(nameof(PostgresCollection))]
[Trait("Category", "Integration")] // Docker
public sealed class ProcessedMessageCleanupServiceTests(PostgresContainerFixture fixture)
{
    private sealed class RecordingProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Category, string Message)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(RecordingProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries) owner.Entries.Add((logLevel, category, formatter(state, exception) + exception));
            }
        }
    }

    [Theory]
    [InlineData(5)]     // stops while a cleanup runs
    [InlineData(3000)]  // stops while waiting for the next tick
    public async Task A_normal_stop_logs_no_error(int intervalMs)
    {
        var logs = new RecordingProvider();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Production });
        builder.Logging.AddProvider(logs);
        builder.Services.AddKotoWolverine();
        builder.Services.AddPostgresProcessedMessageStore(fixture.ConnectionString,
            o => o.CleanupInterval = TimeSpan.FromMilliseconds(intervalMs));
        builder.UseWolverine(o =>
        {
            o.Discovery.DisableConventionalDiscovery();
            o.UseKotoDurableOutbox(fixture.ConnectionString);
            o.PollOften();
        });

        using (var host = builder.Build())
        {
            await host.StartAsync();
            await Task.Delay(300);
            await host.StopAsync();
        }

        logs.Entries.Where(e => e.Level >= LogLevel.Warning && !e.Category.StartsWith("Wolverine", StringComparison.Ordinal))
            .Should().BeEmpty();
    }
}
