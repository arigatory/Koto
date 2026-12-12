using Bonus.Application.Accounts;
using Bonus.Application.Contracts;
using Bonus.Application.Notices;
using Bonus.Application.TopUps;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Partner;
using Bonus.Worker.Jobs;
using Bonus.Worker.Partner;
using Bonus.Domain.Withdrawals;
using Bonus.Worker.Subscribers;
using Koto.Application;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Consuming;
using Koto.Scheduling;
using Koto.Testing.Fakes;
using Koto.Testing.Scenarios;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Wolverine;

namespace Bonus.Tests;

/// <summary>
/// The bonus service and the partner in one process, for the saga scenarios. The service keeps its aggregates in
/// memory; the partner is the fake of Bonus.Partner behind a real HTTP pipeline in memory, so the worker's own client,
/// consumers and jobs run as they are. A scenario decides what the partner does and when a message or a job runs.
/// <para>
/// <b>The invariant is checked after every call to the partner and after every step:</b> ours + theirs is never more
/// than there was at the start. A scenario ends with <see cref="EndsEvenAsync"/>: nothing waits and the sum is the same.
/// </para>
/// </summary>
internal sealed class BonusAndPartner : IAsyncDisposable
{
    private readonly WebApplicationFactory<Programme> _partnerHost = new();
    private readonly ServiceProvider _services;
    private readonly InMemoryStore _store;
    private readonly List<(LogLevel Level, string Message)> _log = [];
    private readonly List<IIntegrationEvent> _undelivered = [];
    private int _published;
    private int _total;

    public BonusAndPartner()
    {
        Partner = _partnerHost.Services.GetRequiredService<Programme>();
        // No resilience pipeline of AddServiceHttpClient here: a scenario decides every answer itself.
        PartnerClient = new PartnerClient(_partnerHost.CreateDefaultClient(new CheckAfterEveryCall(this)));

        var useCases = typeof(WithdrawPointsHandler).Assembly;
        _services = new ServiceCollection()
            .AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning).AddProvider(new Lines(_log)))
            .AddKotoApplication(o => o.AddTransactionBehavior(), useCases)
            .AddKotoInMemoryPersistence()
            .AddScoped<IAccountRepository, Accounts>()
            .AddScoped<ITransferRepository, Transfers>()
            .AddScoped<ITransferNoticeRepository, Notices>()
            .AddScoped<IWithdrawalRepository, Withdrawals>()
            .AddScoped<ITopUpRepository, TopUps>()
            .AddSingleton<TimeProvider>(Clock)
            .AddSingleton<IPartnerProgramme>(PartnerClient)
            .AddSingleton<IProcessedMessageStore>(new InMemoryProcessedMessageStore(Options.Create(new KotoWolverineOptions())))
            .AddScoped<CreditAtThePartner>()
            .AddScoped<HoldAtThePartner>()
            .AddTransient<SettleWithdrawals>()
            .AddTransient<SettleTopUps>()
            .BuildServiceProvider();
        _store = _services.GetRequiredService<InMemoryStore>();
        Bonus = new Scenario(_services);
    }

    public Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));

    /// <summary>The commands and queries of the service, as a client sends them.</summary>
    public Scenario Bonus { get; }

    /// <summary>The fake partner: its faults are set here.</summary>
    public Programme Partner { get; }

    /// <summary>The worker's client of the partner, for a call the scenario makes itself (a step cut short by a crash).</summary>
    public PartnerClient PartnerClient { get; }

    /// <summary>The lines a person is alerted by: what has waited for the partner past the deadline, one line a run of a job.</summary>
    public IReadOnlyList<string> Alerts => Errors("waited for the partner");

    private IReadOnlyList<string> Errors(string about)
    {
        lock (_log) return [.. _log.Where(line => line.Level == LogLevel.Error && line.Message.Contains(about)).Select(line => line.Message)];
    }

    /// <summary>A member with points here and points at the partner; <c>null</c>: the partner does not know the member.</summary>
    public async Task<Guid> MemberAsync(int ours, int? theirs)
    {
        var member = Guid.NewGuid();
        await Bonus.Succeeds(new OpenAccountCommand(member, ours));
        if (theirs is { } points) Partner.Enroll(member, points);
        _total += ours + (theirs ?? 0);
        return member;
    }

    public async Task<Guid> WithdrawAsync(Guid member, int points, Reward reward)
    {
        var id = Guid.NewGuid();
        _ = await Bonus.Succeeds(new WithdrawPointsCommand(id, member, points, reward));
        return id;
    }

    public async Task<WithdrawalDto> WithdrawalAsync(Guid id) => await Bonus.Succeeds(new GetWithdrawalQuery(id));

    public async Task<Guid> TopUpAsync(Guid member, int points)
    {
        var id = Guid.NewGuid();
        _ = await Bonus.Succeeds(new TopUpPointsCommand(id, member, points));
        return id;
    }

    public async Task<TopUpDto> TopUpAsync(Guid id) => await Bonus.Succeeds(new GetTopUpQuery(id));

    /// <summary>The partner's deadline passes (it is the same for a withdrawal and a top-up).</summary>
    public void TheDeadlinePasses() => Clock.Advance(Withdrawal.PartnerDeadline + TimeSpan.FromSeconds(1));

    public async Task<int> OursAsync() => await Bonus.Succeeds(new TotalBalanceQuery());

    public int Theirs => Partner.Read().Spendable;

    // ── The partner's faults ──

    public void PartnerIsDown() => Partner.FailBefore = 1;

    public void PartnerLosesItsAnswers() => Partner.LoseAnswer = 1;

    public void PartnerIsHealthy() => (Partner.FailBefore, Partner.LoseAnswer) = (0, 0);

    // ── Messages: the fast path ──

    /// <summary>
    /// Every message that has not been consumed yet goes to its consumer once. A message whose consumer throws (the
    /// partner did not answer) stays for the next call. The service discards such a message; the tests keep it, because
    /// a message may still arrive late — after a crash of the worker — and that is the harder case.
    /// </summary>
    public async Task DeliverMessagesAsync()
    {
        TakePublished();
        foreach (var message in _undelivered.ToList())
        {
            await using var scope = _services.CreateAsyncScope();
            var context = Substitute.For<IMessageContext>();
            context.Envelope.Returns(new Wolverine.Envelope(message));
            try
            {
                await (message switch
                {
                    PartnerCreditRequested credit => scope.ServiceProvider.GetRequiredService<CreditAtThePartner>().HandleAsync(credit, context, default),
                    PartnerHoldRequested hold => scope.ServiceProvider.GetRequiredService<HoldAtThePartner>().HandleAsync(hold, context, default),
                    _ => Task.CompletedTask,
                });
                _undelivered.Remove(message);
            }
            catch (PartnerDidNotAnswerException)
            {
                // delivered again later
            }
        }

        await NothingIsDoubledAsync();
    }

    /// <summary>How many messages the service has sent so far.</summary>
    public int MessagesSent => _store.Published.Count;

    /// <summary>The messages die in the dead letter queue: none of those published so far will ever be delivered.</summary>
    public void MessagesAreLost()
    {
        TakePublished();
        _undelivered.Clear();
    }

    private void TakePublished()
    {
        var published = _store.Published;
        _undelivered.AddRange(published.Skip(_published));
        _published = published.Count;
    }

    // ── The jobs: the guarantee ──

    /// <summary>One firing of each job.</summary>
    public async Task RunJobsAsync()
    {
        await _services.GetRequiredService<SettleWithdrawals>().ExecuteAsync(default);
        await _services.GetRequiredService<SettleTopUps>().ExecuteAsync(default);

        Errors("failed to process").Should().BeEmpty("a job makes every step without an exception");
        await NothingIsDoubledAsync();
    }

    // ── The invariant ──

    /// <summary>Ours + theirs is at most what there was. Less is fine for a while: debited here, not credited there yet.</summary>
    public async Task NothingIsDoubledAsync()
    {
        var ours = await TotalAsync();
        var theirs = Theirs;
        (ours + theirs).Should().BeLessThanOrEqualTo(_total, $"points exist twice: ours {ours} + theirs {theirs}, there were {_total}\n{Bonus}");
    }

    /// <summary>The end of a scenario: nothing waits for the partner, and every point is on one side.</summary>
    public async Task EndsEvenAsync()
    {
        (await Bonus.Succeeds(new FindWaitingWithdrawalsQuery(null, 10))).Should().BeEmpty("no withdrawal may be left waiting");
        (await Bonus.Succeeds(new FindWaitingTopUpsQuery(null, 10))).Should().BeEmpty("no top-up may be left waiting");

        var ours = await TotalAsync();
        var theirs = Theirs;
        (ours + theirs).Should().Be(_total, $"ours {ours} + theirs {theirs} must be what there was\n{Bonus}");
    }

    // Not a step of the story: read past the Scenario.
    private async Task<int> TotalAsync()
    {
        await using var scope = _services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().QueryAsync(new TotalBalanceQuery())).Value;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        await _partnerHost.DisposeAsync();
    }

    // Right after the partner answered — before the service records anything — the sum must hold too.
    private sealed class CheckAfterEveryCall(BonusAndPartner world) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await world.NothingIsDoubledAsync();
            return response;
        }
    }

    private sealed class Lines(List<(LogLevel, string)> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines) lines.Add((logLevel, formatter(state, exception)));
        }
        public void Dispose() { }
    }
}
