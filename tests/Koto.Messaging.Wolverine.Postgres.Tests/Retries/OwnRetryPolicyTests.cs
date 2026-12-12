using System.Collections.Concurrent;
using AwesomeAssertions;
using JasperFx;
using JasperFx.Core;
using Koto.Application;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime.Handlers;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Retries;

public sealed class SmtpIsDown(string message) : Exception(message);

/// <summary>A mail server that is down until it is repaired.</summary>
public sealed class Smtp
{
    public bool Down { get; set; } = true;

    public ConcurrentDictionary<Guid, int> Attempts { get; } = new();

    public ConcurrentBag<Guid> Sent { get; } = [];

    public void Send(Guid to)
    {
        Attempts.AddOrUpdate(to, 1, (_, n) => n + 1);
        if (Down)
            throw new SmtpIsDown("the mail server does not answer");
        Sent.Add(to);
    }
}

/// <summary>Work after the commit: the service tells itself to write a letter.</summary>
public sealed record LetterRequested(Guid UserId) : IntegrationEvent;

public sealed record ReminderRequested(Guid UserId) : IntegrationEvent;

/// <summary>Goes to an outside system, so it has its own retries: a longer tail than Koto's, then the dead letters.</summary>
public static class LetterRequestedHandler
{
    // Wolverine's rule for one handler; it is read before the service-wide policy of Koto. In a service the steps are
    // minutes (ScheduleRetry(1.Minutes(), 5.Minutes(), 30.Minutes())), here milliseconds.
    public static void Configure(HandlerChain chain) =>
        chain.OnException<SmtpIsDown>()
            .RetryWithCooldown(TimeSpan.FromMilliseconds(50))
            .Then.ScheduleRetry(TimeSpan.FromMilliseconds(100))
            .Then.MoveToErrorQueue();

    public static void Handle(LetterRequested letter, Smtp smtp) => smtp.Send(letter.UserId);
}

/// <summary>The same outside system without its own rule: Koto's policy applies.</summary>
public static class ReminderRequestedHandler
{
    public static void Handle(ReminderRequested reminder, Smtp smtp) => smtp.Send(reminder.UserId);
}

/// <summary>
/// identity notes 4: a handler that calls an outside system sets its own retry policy with Wolverine's
/// <c>Configure(HandlerChain)</c>, on top of the policy of <c>UseKotoInProcessMessaging</c>; what is left in the dead
/// letters (Postgres, <c>wolverine_dead_letters</c>) is read and replayed with Wolverine's own tools.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class OwnRetryPolicyTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    private static void Configure(WolverineOptions opts, string db, Action<WolverineOptions>? service = null)
    {
        opts.UseKotoDurableOutbox(db);
        opts.PollOften();
        opts.UseKotoInProcessMessaging();
        service?.Invoke(opts);
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(LetterRequestedHandler))
            .IncludeType(typeof(ReminderRequestedHandler));
    }

    private static IHostBuilder Builder(string db, Smtp smtp, Action<WolverineOptions>? service = null) =>
        Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Production)
            .UseWolverine(opts => Configure(opts, db, service))
            .ConfigureServices(services =>
            {
                services.AddSingleton(smtp);
                services.AddKotoWolverine();
                services.AddKotoApplication(o => o.ValidateHandlers = false);
            });

    private static async Task<IReadOnlyList<DeadLetterEnvelope>> DeadLettersAsync(IHost host)
    {
        var store = host.Services.GetRequiredService<IMessageStore>();
        var results = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(TimeRange.AllTime()), CancellationToken.None);
        return results.Envelopes;
    }

    private static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done, int seconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var value = await read();
        while (!done(value) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);
            value = await read();
        }

        return value;
    }

    private static Task PublishAsync(IHost host, object message) =>
        host.Services.CreateScope().ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(message).AsTask();

    [Fact]
    public async Task A_handler_with_its_own_rule_follows_it_and_the_others_keep_the_Koto_policy()
    {
        var db = await postgres.CreateDatabaseAsync("retries_" + Guid.NewGuid().ToString("N")[..8]);
        var smtp = new Smtp();
        using var host = await Builder(db, smtp).StartAsync();
        var letter = Guid.NewGuid();
        var reminder = Guid.NewGuid();

        await PublishAsync(host, new LetterRequested(letter) { OccurredAt = DateTimeOffset.UnixEpoch });
        await PublishAsync(host, new ReminderRequested(reminder) { OccurredAt = DateTimeOffset.UnixEpoch });

        var dead = await EventuallyAsync(() => DeadLettersAsync(host), d => d.Count > 0);
        dead.Should().ContainSingle().Which.MessageType.Should().Contain(nameof(LetterRequested));
        smtp.Attempts[letter].Should().Be(3, "its own rule: the first attempt, one at once, one scheduled, then dead letters");

        // Koto's policy: 200 ms, 1 s and 3 s at once, then 10 s, 30 s, 60 s scheduled, then dead letters.
        await EventuallyAsync(() => Task.FromResult(smtp.Attempts.GetValueOrDefault(reminder)), n => n >= 4, seconds: 15);
        smtp.Attempts[reminder].Should().BeGreaterThanOrEqualTo(4);
        (await DeadLettersAsync(host)).Should().ContainSingle("the reminder is still being retried");
        await host.StopAsync();
    }

    public enum Order
    {
        BeforeKoto,
        AfterKoto,
        ConfigureWolverine,
    }

    // Owner decision 5 (round 4): Koto's catch-all policy goes last, so a service-wide rule for an exception type wins
    // wherever it is written.
    [Theory]
    [InlineData(Order.BeforeKoto)]
    [InlineData(Order.AfterKoto)]
    [InlineData(Order.ConfigureWolverine)]
    public async Task A_service_wide_rule_for_an_exception_wins_over_Koto_policy_in_any_order(Order order)
    {
        var db = await postgres.CreateDatabaseAsync("global_" + Guid.NewGuid().ToString("N")[..8]);
        var smtp = new Smtp();
        static void Rule(WolverineOptions opts) => opts.Policies.OnException<SmtpIsDown>().MoveToErrorQueue();
        var builder = Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Production)
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                if (order == Order.BeforeKoto)
                    Rule(opts);
                opts.UseKotoInProcessMessaging();
                if (order == Order.AfterKoto)
                    Rule(opts);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReminderRequestedHandler));
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton(smtp);
                services.AddKotoWolverine();
                services.AddKotoApplication(o => o.ValidateHandlers = false);
                if (order == Order.ConfigureWolverine)
                    services.ConfigureWolverine(Rule);
            });
        using var host = await builder.StartAsync();
        var reminder = Guid.NewGuid();

        await PublishAsync(host, new ReminderRequested(reminder) { OccurredAt = DateTimeOffset.UnixEpoch });

        (await EventuallyAsync(() => DeadLettersAsync(host), d => d.Count > 0, seconds: 10)).Should().ContainSingle();
        smtp.Attempts[reminder].Should().Be(1, "the service's rule moves it to the dead letters at once");
        await host.StopAsync();
    }

    [Fact]
    public async Task A_dead_letter_is_replayed_once_the_outside_system_is_back()
    {
        var db = await postgres.CreateDatabaseAsync("replay_" + Guid.NewGuid().ToString("N")[..8]);
        var smtp = new Smtp();
        using var host = await Builder(db, smtp).StartAsync();
        var letter = Guid.NewGuid();
        await PublishAsync(host, new LetterRequested(letter) { OccurredAt = DateTimeOffset.UnixEpoch });
        (await EventuallyAsync(() => DeadLettersAsync(host), d => d.Count > 0)).Should().ContainSingle();

        smtp.Down = false;
        var store = host.Services.GetRequiredService<IMessageStore>();
        await store.DeadLetters.ReplayMatchingAsync(
            new DeadLetterEnvelopeQuery(TimeRange.AllTime()) { MessageType = typeof(LetterRequested).FullName }, CancellationToken.None);

        (await EventuallyAsync(() => Task.FromResult(smtp.Sent.Contains(letter)), sent => sent)).Should().BeTrue();
        (await EventuallyAsync(() => DeadLettersAsync(host), d => d.Count == 0)).Should().BeEmpty();
        await host.StopAsync();
    }

    // The same from the command line of the service: `dotnet run -- storage replay` (Program.cs ends with
    // `return await app.RunJasperFxCommands(args);`). The command marks the dead letters replayable; the running
    // service picks them up.
    [Fact]
    public async Task The_storage_replay_command_of_the_service_replays_its_dead_letters()
    {
        var db = await postgres.CreateDatabaseAsync("cli_" + Guid.NewGuid().ToString("N")[..8]);
        var smtp = new Smtp();
        using var host = await Builder(db, smtp).StartAsync();
        var letter = Guid.NewGuid();
        await PublishAsync(host, new LetterRequested(letter) { OccurredAt = DateTimeOffset.UnixEpoch });
        (await EventuallyAsync(() => DeadLettersAsync(host), d => d.Count > 0)).Should().ContainSingle();
        smtp.Down = false;

        var exitCode = await Builder(db, new Smtp()).RunJasperFxCommands(["storage", "replay"]);

        exitCode.Should().Be(0);
        (await EventuallyAsync(() => Task.FromResult(smtp.Sent.Contains(letter)), sent => sent)).Should().BeTrue();
        await host.StopAsync();
    }
}
