using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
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
    /// <summary>Waits, after calling other systems <paramref name="Calls"/> times (a sensor reports each call).</summary>
    private sealed record Wait(int Milliseconds, int Calls = 0, int CallsOfAConsumerInside = 0) : ICommand;

    private sealed class WaitHandler : ICommandHandler<Wait>
    {
        public async Task<AppResult> HandleAsync(Wait command, CancellationToken ct = default)
        {
            for (var call = 0; call < command.Calls; call++)
                CommandTransaction.CountOutgoingCall().Should().Be(typeof(Wait));
            if (command.CallsOfAConsumerInside > 0)
            {
                // A consumer invoked from the handler (IMessageBus.InvokeAsync) calls another system in ToCommandAsync.
                _ = await CommandTransaction.OnlyTheCommandCommits("Billing.ChargeOnOrder", command: null, mark: null, () =>
                {
                    for (var call = 0; call < command.CallsOfAConsumerInside; call++)
                        CommandTransaction.CountOutgoingCall().Should().Be(typeof(Wait));
                    return Task.FromResult(0);
                });
            }

            await Task.Delay(command.Milliseconds, ct);
            return AppResult.Ok;
        }
    }

    /// <summary>The first attempt calls another system three times and loses a race; the second calls once and waits.</summary>
    private sealed record CallLoseThenWait(int Milliseconds) : ICommand;

    private sealed class CallLoseThenWaitHandler : ICommandHandler<CallLoseThenWait>
    {
        private int _attempts;

        public async Task<AppResult> HandleAsync(CallLoseThenWait command, CancellationToken ct = default)
        {
            if (++_attempts == 1)
            {
                for (var call = 0; call < 3; call++)
                    CommandTransaction.CountOutgoingCall();
                throw new DBConcurrencyException("Another request changed Account at the same time.");
            }

            CommandTransaction.CountOutgoingCall();
            await Task.Delay(command.Milliseconds, ct);
            return AppResult.Ok;
        }
    }

    private sealed record Look : IQuery<int>;

    private sealed class LookHandler : IQueryHandler<Look, int>
    {
        public Task<AppResult<int>> HandleAsync(Look query, CancellationToken ct = default) =>
            Task.FromResult<AppResult<int>>(CommandTransaction.CountOutgoingCall() is null ? 0 : 1);
    }

    /// <summary>Waits, then loses the race for a row the way the database reports it.</summary>
    private sealed record WaitAndLose(int Milliseconds, string Failure) : ICommand;

    private sealed class WaitAndLoseHandler : ICommandHandler<WaitAndLose>
    {
        public async Task<AppResult> HandleAsync(WaitAndLose command, CancellationToken ct = default)
        {
            await Task.Delay(command.Milliseconds, ct);
            throw command.Failure == "changed"
                ? new DBConcurrencyException("Another request changed Account at the same time.")
                : new FakeDbException(command.Failure);
        }
    }

    /// <summary>The stand-in for a provider exception that carries a SQLSTATE (Npgsql's PostgresException does).</summary>
    private sealed class FakeDbException(string sqlState) : DbException("database said no")
    {
        public override string SqlState { get; } = sqlState;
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

    private static async Task SendAsync(ICommandBase command, Warnings warnings, TimeSpan? slowTransaction, bool watched = true)
    {
        var services = new ServiceCollection();
        if (watched)
            services.WatchOutgoingCalls();
        services.AddSingleton(warnings);
        services.AddSingleton(typeof(ILogger<>), typeof(WarningLogger<>));
        services.AddScoped<IUnitOfWork, Uow>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts: command is WaitAndLose ? 1 : 3, slowTransaction: slowTransaction); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<Wait>, WaitHandler>();
        services.AddTransient<ICommandHandler<WaitAndLose>, WaitAndLoseHandler>();
        services.AddScoped<ICommandHandler<CallLoseThenWait>, CallLoseThenWaitHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
        if (command is Wait wait)
        {
            (await dispatcher.SendAsync(wait)).IsSuccess.Should().BeTrue();
            return;
        }

        if (command is CallLoseThenWait callLoseThenWait)
        {
            (await dispatcher.SendAsync(callLoseThenWait)).IsSuccess.Should().BeTrue();
            return;
        }

        try
        {
            _ = await dispatcher.SendAsync((WaitAndLose)command);
        }
        catch (DbException)
        {
            // A lock timeout the behavior does not repeat reaches the caller; the log line is what this test reads.
        }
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

    /// <summary>
    /// The owner's decisions B7 (round 4) and 10 (round 5): the warning says what the attempt did. It made HTTP calls
    /// through IHttpClientFactory: their number. It made none: the time went into waiting for rows or into long queries.
    /// Nothing in the service counts the calls: the warning says so instead of guessing.
    /// </summary>
    [Fact]
    public async Task A_slow_transaction_with_outgoing_calls_says_how_many()
    {
        var warnings = new Warnings();

        await SendAsync(new Wait(60, Calls: 2), warnings, slowTransaction: TimeSpan.FromMilliseconds(10));

        var warning = warnings.Entries.Should().ContainSingle().Subject;
        warning.Id.Id.Should().Be(1102);
        warning.Message.Should().Contain(nameof(Wait)).And.Contain("HTTP calls through IHttpClientFactory inside it: 2")
            .And.Contain("belongs before or after the command").And.NotContain("INonTransactionalCommand");
    }

    // Review Б-2 of round 5: the consumer runs inside the command, so its calls are calls of the command's attempt.
    [Fact]
    public async Task A_call_of_a_consumer_invoked_inside_the_command_counts_into_the_commands_attempt()
    {
        var warnings = new Warnings();

        await SendAsync(new Wait(60, Calls: 1, CallsOfAConsumerInside: 2), warnings, slowTransaction: TimeSpan.FromMilliseconds(10));

        var warning = warnings.Entries.Should().ContainSingle().Subject;
        warning.Id.Id.Should().Be(1102);
        warning.Message.Should().Contain("HTTP calls through IHttpClientFactory inside it: 3");
    }

    [Fact]
    public async Task A_slow_transaction_without_outgoing_calls_says_it_waited_for_rows_or_ran_long_queries()
    {
        var warnings = new Warnings();

        await SendAsync(new Wait(60), warnings, slowTransaction: TimeSpan.FromMilliseconds(10));

        var warning = warnings.Entries.Should().ContainSingle().Subject;
        warning.Id.Id.Should().Be(1102);
        warning.Message.Should().Contain(nameof(Wait))
            .And.Contain("made no HTTP calls through IHttpClientFactory: the command waited for rows or ran long queries")
            .And.NotContain("belongs before or after the command");
    }

    [Fact]
    public async Task Every_attempt_counts_its_own_calls()
    {
        var warnings = new Warnings();

        await SendAsync(new CallLoseThenWait(60), warnings, slowTransaction: TimeSpan.FromMilliseconds(30));

        warnings.Entries.Should().ContainSingle().Which.Message.Should().Contain("HTTP calls through IHttpClientFactory inside it: 1");
    }

    [Fact]
    public async Task A_slow_transaction_in_a_service_that_does_not_count_its_calls_says_they_are_not_counted()
    {
        var warnings = new Warnings();

        await SendAsync(new Wait(60), warnings, slowTransaction: TimeSpan.FromMilliseconds(10), watched: false);

        var warning = warnings.Entries.Should().ContainSingle().Subject;
        warning.Id.Id.Should().Be(1102);
        warning.Message.Should().Contain(nameof(Wait)).And.Contain("HTTP calls are not counted in this service")
            .And.Contain("AddKotoObservability").And.NotContain("waited for rows");
    }

    [Fact]
    public async Task Outside_a_command_transaction_nothing_is_counted()
    {
        CommandTransaction.CountOutgoingCall().Should().BeNull();

        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWork, Uow>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<IQueryHandler<Look, int>, LookHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().QueryAsync(new Look())).Value.Should().Be(0);
    }

    /// <summary>
    /// probe4-transfer Н3, the owner's decision 6: under contention the slow attempts are those that waited for a row
    /// (a deadlock costs deadlock_timeout, 1 s); the warning names the wait, not a call to another system.
    /// </summary>
    [Theory]
    [InlineData("40P01", "deadlock")]
    [InlineData("40001", "serialization failure")]
    [InlineData("55P03", "lock timeout")]
    [InlineData("changed", "changed by another command")]
    public async Task A_slow_attempt_that_lost_a_race_for_a_row_says_it_waited_for_the_row(string failure, string named)
    {
        var warnings = new Warnings();

        await SendAsync(new WaitAndLose(60, failure), warnings, slowTransaction: TimeSpan.FromMilliseconds(10));

        // The command gave up as well (1104); the slow attempt is one warning, 1103.
        var warning = warnings.Entries.Where(e => e.Id.Id != 1104).Should().ContainSingle().Subject;
        warning.Id.Id.Should().Be(1103);
        warning.Message.Should().Contain(nameof(WaitAndLose)).And.Contain("waited for a row lock").And.Contain(named)
            .And.NotContain("another system");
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
