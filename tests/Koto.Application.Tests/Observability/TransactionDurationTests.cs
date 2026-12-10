using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koto.Application.Tests.Observability;

/// <summary>
/// review3-runtime 7, the owner's decision 5(b): every attempt of a command records how long it held its transaction
/// (<c>koto.transaction.duration</c>), and one that held it longer than the threshold is logged at <c>Warning</c>.
/// </summary>
[Collection(nameof(TelemetryCollection))]
public sealed class TransactionDurationTests
{
    private sealed record Wait(int Milliseconds) : ICommand;

    private sealed class WaitHandler : ICommandHandler<Wait>
    {
        public async Task<AppResult> HandleAsync(Wait command, CancellationToken ct = default)
        {
            await Task.Delay(command.Milliseconds, ct);
            return AppResult.Ok;
        }
    }

    private sealed class Uow : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Warnings
    {
        public ConcurrentQueue<(EventId Id, string Message)> Entries { get; } = new();
    }

    private sealed class WarningLogger<T>(Warnings warnings) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                warnings.Entries.Enqueue((eventId, formatter(state, exception)));
        }
    }

    private static async Task SendAsync(Wait command, Warnings warnings, TimeSpan? slowTransaction)
    {
        var services = new ServiceCollection();
        services.AddSingleton(warnings);
        services.AddSingleton(typeof(ILogger<>), typeof(WarningLogger<>));
        services.AddScoped<IUnitOfWork, Uow>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(slowTransaction: slowTransaction); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<Wait>, WaitHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Every_attempt_records_how_long_it_held_the_transaction()
    {
        var held = new ConcurrentQueue<(double Seconds, Dictionary<string, object?> Tags)>();
        using var meters = new MeterListener();
        meters.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == KotoDiagnostics.Name && instrument.Name == "koto.transaction.duration")
                listener.EnableMeasurementEvents(instrument);
        };
        meters.SetMeasurementEventCallback<double>((_, value, tags, _) =>
            held.Enqueue((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
        meters.Start();

        await SendAsync(new Wait(30), new Warnings(), slowTransaction: null);

        var measurement = held.Should().ContainSingle(m => Equals(m.Tags[KotoDiagnostics.RequestTypeTag], typeof(Wait).FullName)).Subject;
        measurement.Seconds.Should().BeGreaterThanOrEqualTo(0.025);
        measurement.Tags["koto.transaction.outcome"].Should().Be("committed");
    }

    [Fact]
    public async Task A_transaction_held_longer_than_the_threshold_is_a_warning()
    {
        var warnings = new Warnings();

        await SendAsync(new Wait(60), warnings, slowTransaction: TimeSpan.FromMilliseconds(10));

        var warning = warnings.Entries.Should().ContainSingle().Subject;
        warning.Id.Id.Should().Be(1102);
        warning.Message.Should().Contain(nameof(Wait)).And.Contain("INonTransactionalCommand");
    }

    [Fact]
    public async Task A_quick_transaction_and_a_switched_off_threshold_say_nothing()
    {
        var warnings = new Warnings();

        await SendAsync(new Wait(0), warnings, slowTransaction: null);
        await SendAsync(new Wait(30), warnings, slowTransaction: Timeout.InfiniteTimeSpan);

        warnings.Entries.Should().BeEmpty();
    }
}
