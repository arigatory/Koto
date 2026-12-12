using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Koto.Observability.Tests;

/// <summary>
/// The owner's decision A2 (round 4): an outgoing HTTP call while a command holds its transaction, from the handler or
/// from one of its domain event handlers, is a warning (the command, the method, the address without the query) at most
/// once a minute for a command and an address, and every such call counts in <c>koto.transaction.http_calls</c>. Any
/// client from <c>IHttpClientFactory</c> is watched; a call outside a command transaction says nothing.
/// </summary>
public sealed class OutgoingCallSensorTests
{
    private const int SensorEvent = 1110;

    // ── A service with a payments API behind a client from IHttpClientFactory ──

    private sealed record Charge(string Path) : ICommand;

    private sealed class ChargeHandler(IHttpClientFactory clients) : ICommandHandler<Charge>
    {
        public async Task<AppResult> HandleAsync(Charge command, CancellationToken ct = default)
        {
            using var response = await clients.CreateClient("payments").GetAsync(command.Path, ct);
            return AppResult.Ok;
        }
    }

    private sealed record Pay : ICommand;

    private sealed class PayHandler(TestUnitOfWork uow) : ICommandHandler<Pay>
    {
        public Task<AppResult> HandleAsync(Pay command, CancellationToken ct = default)
        {
            uow.Raise(new Paid());
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record Paid : DomainEvent;

    private sealed class NotifyBankWhenPaid(IHttpClientFactory clients) : IDomainEventHandler<Paid>
    {
        public async Task<AppResult> HandleAsync(Paid domainEvent, CancellationToken ct)
        {
            using var response = await clients.CreateClient("payments").PostAsync("notifications", content: null, ct);
            return AppResult.Ok;
        }
    }

    private sealed record Balance(string Path) : IQuery<int>;

    private sealed class BalanceHandler(IHttpClientFactory clients) : IQueryHandler<Balance, int>
    {
        public async Task<AppResult<int>> HandleAsync(Balance query, CancellationToken ct = default)
        {
            using var response = await clients.CreateClient("payments").GetAsync(query.Path, ct);
            return 1;
        }
    }

    /// <summary>A unit of work without storage that hands the raised events to the dispatcher on commit.</summary>
    private sealed class TestUnitOfWork(DomainEventDispatcher events) : IUnitOfWork
    {
        private readonly List<IDomainEvent> _raised = [];

        public void Raise(IDomainEvent domainEvent) => _raised.Add(domainEvent);

        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task CommitAsync(CancellationToken ct = default) =>
            events.DispatchAsync(_ =>
            {
                IReadOnlyList<IDomainEvent> taken = [.. _raised];
                _raised.Clear();
                return Task.FromResult(taken);
            }, ct);

        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Answer200 : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Warnings : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(int Id, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Entries.Enqueue((eventId.Id, formatter(state, exception)));
        }

        public void Dispose()
        {
        }

        public IEnumerable<string> Sensor => Entries.Where(e => e.Id == SensorEvent).Select(e => e.Message);
    }

    /// <summary>Every <c>koto.transaction.http_calls</c> measurement, with its tags.</summary>
    private sealed class HttpCalls : IDisposable
    {
        private readonly MeterListener _listener = new();

        public HttpCalls()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == KotoDiagnostics.Name && instrument.Name == "koto.transaction.http_calls")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
                Measurements.Enqueue((value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
            _listener.Start();
        }

        public ConcurrentQueue<(long Value, Dictionary<string, object?> Tags)> Measurements { get; } = new();

        public long Of<TCommand>() =>
            Measurements.Where(m => Equals(m.Tags[KotoDiagnostics.RequestTypeTag], typeof(TCommand).FullName)).Sum(m => m.Value);

        public void Dispose() => _listener.Dispose();
    }

    private static IHost Service(Warnings warnings, TimeProvider? time = null, TimeSpan? slowTransaction = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddKotoObservability(o => o.ServiceName = "tests");
        builder.Services.AddSingleton<ILoggerFactory>(new LoggerFactory([warnings]));
        if (time is not null)
            builder.Services.AddSingleton(time);
        builder.Services.AddKotoApplication(o =>
        {
            o.AddTransactionBehavior(slowTransaction: slowTransaction ?? Timeout.InfiniteTimeSpan);
            o.ValidateHandlers = false;
        });
        builder.Services.AddScoped<TestUnitOfWork>();
        builder.Services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<TestUnitOfWork>());
        builder.Services.AddTransient<ICommandHandler<Charge>, ChargeHandler>();
        builder.Services.AddTransient<ICommandHandler<Pay>, PayHandler>();
        builder.Services.AddTransient<IDomainEventHandler<Paid>, NotifyBankWhenPaid>();
        builder.Services.AddTransient<IQueryHandler<Balance, int>, BalanceHandler>();
        builder.Services.AddHttpClient("payments", client => client.BaseAddress = new Uri("https://pay.example/"))
            .ConfigurePrimaryHttpMessageHandler(() => new Answer200());
        return builder.Build();
    }

    private static async Task SendAsync(IHost service, ICommandBase command)
    {
        await using var scope = service.Services.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>();
        var result = command switch
        {
            Charge charge => await dispatcher.SendAsync(charge),
            Pay pay => await dispatcher.SendAsync(pay),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
        result.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task A_call_from_a_command_is_a_warning_with_the_command_the_method_and_the_address_without_the_query()
    {
        var warnings = new Warnings();
        using var calls = new HttpCalls();
        using var service = Service(warnings, slowTransaction: TimeSpan.Zero);

        await SendAsync(service, new Charge("charges/42?card=4111111111111111"));

        var warning = warnings.Sensor.Should().ContainSingle().Subject;
        warning.Should().Contain(nameof(Charge)).And.Contain("GET https://pay.example/charges/42")
            .And.NotContain("4111").And.NotContain("?");
        var measurement = calls.Measurements.Should()
            .ContainSingle(m => Equals(m.Tags[KotoDiagnostics.RequestTypeTag], typeof(Charge).FullName)).Subject;
        measurement.Value.Should().Be(1);
        measurement.Tags["http.request.method"].Should().Be("GET");
        measurement.Tags["server.address"].Should().Be("pay.example");

        // B7: the slow transaction warning (event 1102) knows the attempt called another system.
        warnings.Entries.Should().Contain(e => e.Id == 1102 && e.Message.Contains("HTTP calls through IHttpClientFactory inside it: 1"));
    }

    [Fact]
    public async Task A_call_from_a_domain_event_handler_counts_for_the_command()
    {
        var warnings = new Warnings();
        using var calls = new HttpCalls();
        using var service = Service(warnings);

        await SendAsync(service, new Pay());

        warnings.Sensor.Should().ContainSingle().Which.Should().Contain(nameof(Pay))
            .And.Contain("POST https://pay.example/notifications");
        calls.Of<Pay>().Should().Be(1);
    }

    [Fact]
    public async Task A_call_outside_a_command_transaction_says_nothing()
    {
        var warnings = new Warnings();
        using var calls = new HttpCalls();
        using var service = Service(warnings);
        await using var scope = service.Services.CreateAsyncScope();

        using var plain = await scope.ServiceProvider.GetRequiredService<IHttpClientFactory>()
            .CreateClient("payments").GetAsync("health");
        (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().QueryAsync(new Balance("balance")))
            .IsSuccess.Should().BeTrue();

        warnings.Sensor.Should().BeEmpty();
        calls.Measurements.Should().BeEmpty();
    }

    /// <summary>The owner's decision 11 (round 5): the key is the command, the method and the host, not the path with its ids.</summary>
    [Fact]
    public async Task The_warning_comes_once_a_minute_for_a_command_a_method_and_a_host_and_every_call_counts()
    {
        var warnings = new Warnings();
        var time = new ManualTime();
        using var calls = new HttpCalls();
        using var service = Service(warnings, time);

        await SendAsync(service, new Charge("charges/7?attempt=1"));
        await SendAsync(service, new Charge("charges/8"));
        time.Now += TimeSpan.FromSeconds(30);
        await SendAsync(service, new Charge("refunds/9"));
        await SendAsync(service, new Pay());

        warnings.Sensor.Should().HaveCount(2);
        warnings.Sensor.Should().ContainSingle(w => w.Contains("GET https://pay.example/charges/7"));
        warnings.Sensor.Should().ContainSingle(w => w.Contains("POST https://pay.example/notifications"));

        time.Now += TimeSpan.FromSeconds(31);
        await SendAsync(service, new Charge("refunds/9"));

        warnings.Sensor.Should().HaveCount(3);
        warnings.Sensor.Should().ContainSingle(w => w.Contains("GET https://pay.example/refunds/9"));
        calls.Of<Charge>().Should().Be(4);
    }

    [Fact]
    public async Task Observability_added_twice_counts_a_call_once()
    {
        var warnings = new Warnings();
        using var calls = new HttpCalls();
        var builder = Host.CreateApplicationBuilder();
        builder.AddKotoObservability(o => o.ServiceName = "tests");
        builder.AddKotoObservability(o => o.ServiceName = "tests");
        builder.Services.AddSingleton<ILoggerFactory>(new LoggerFactory([warnings]));
        builder.Services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        builder.Services.AddScoped<TestUnitOfWork>();
        builder.Services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<TestUnitOfWork>());
        builder.Services.AddTransient<ICommandHandler<Charge>, ChargeHandler>();
        builder.Services.AddHttpClient("payments", client => client.BaseAddress = new Uri("https://twice.example/"))
            .ConfigurePrimaryHttpMessageHandler(() => new Answer200());
        using var service = builder.Build();

        await SendAsync(service, new Charge("charges/1"));

        calls.Measurements.Where(m => Equals(m.Tags["server.address"], "twice.example")).Sum(m => m.Value).Should().Be(1);
        warnings.Sensor.Should().ContainSingle();
    }
}
