using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Tests;

public class IntegrationEventConsumerBaseTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────────

    public sealed record UserRegistered(string Name) : IntegrationEvent;

    private sealed class WelcomeMailConsumer(IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<UserRegistered>>? logger = null)
        : IntegrationEventConsumerBase<UserRegistered>(store, logger ?? NullLogger<IntegrationEventConsumerBase<UserRegistered>>.Instance)
    {
        public List<UserRegistered> Handled { get; } = [];
        public bool ThrowOnConsume { get; set; }
        public TimeSpan Delay { get; set; }
        public string? SeenCorrelationId { get; private set; }

        protected override async Task ConsumeAsync(UserRegistered @event, CancellationToken ct)
        {
            SeenCorrelationId = CorrelationContext.Current;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (ThrowOnConsume) throw new InvalidOperationException("consumer failure");
            lock (Handled) Handled.Add(@event);
        }
    }

    private sealed class WalletConsumer(IProcessedMessageStore store)
        : IntegrationEventConsumerBase<UserRegistered>(store, NullLogger<IntegrationEventConsumerBase<UserRegistered>>.Instance)
    {
        public List<UserRegistered> Handled { get; } = [];

        protected override Task ConsumeAsync(UserRegistered @event, CancellationToken ct)
        {
            Handled.Add(@event);
            return Task.CompletedTask;
        }
    }

    internal sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static InMemoryProcessedMessageStore Store() => new(Options.Create(new KotoWolverineOptions()));

    private static Envelope EnvelopeFor(UserRegistered e, string? correlationId = null) =>
        new(e) { CorrelationId = correlationId };

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_new_event_is_consumed_once_and_a_redelivery_is_skipped()
    {
        var consumer = new WelcomeMailConsumer(Store());
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        consumer.Handled.Should().ContainSingle().Which.Should().Be(@event);
    }

    // runtime B4: the key was only EventId, so the second reaction to the same event in one service was skipped.
    [Fact]
    public async Task Two_consumers_of_one_event_in_one_service_both_run()
    {
        var store = Store();
        var mail = new WelcomeMailConsumer(store);
        var wallet = new WalletConsumer(store);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        await mail.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await wallet.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        mail.Handled.Should().ContainSingle();
        wallet.Handled.Should().ContainSingle();
    }

    // runtime I8, probe-b I6: "check → consume → mark" let two parallel copies both through.
    [Fact]
    public async Task Two_parallel_copies_of_one_event_are_consumed_once()
    {
        var consumer = new WelcomeMailConsumer(Store()) { Delay = TimeSpan.FromMilliseconds(200) };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var first = consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        var second = consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        var outcomes = await Task.WhenAll(Capture(first), Capture(second));

        consumer.Handled.Should().ContainSingle();
        // The copy that found the event in progress throws, so Wolverine retries it later
        // instead of dropping it: if the first copy fails, the retry does the work.
        outcomes.Should().ContainSingle(e => e is MessageInProgressException);
    }

    [Fact]
    public async Task A_failed_attempt_releases_the_event_so_the_retry_consumes_it()
    {
        var consumer = new WelcomeMailConsumer(Store()) { ThrowOnConsume = true };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();

        consumer.ThrowOnConsume = false;
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        consumer.Handled.Should().ContainSingle();
    }

    // probe-b M4: one Information line per message, and the correlation id was (null).
    [Fact]
    public async Task Each_message_is_logged_at_debug_and_the_correlation_comes_from_the_envelope()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var consumer = new WelcomeMailConsumer(Store(), logger);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        await consumer.HandleAsync(@event, EnvelopeFor(@event, "corr-from-envelope"), CancellationToken.None);

        logger.Entries.Should().NotBeEmpty().And.OnlyContain(e => e.Level == LogLevel.Debug);
        consumer.SeenCorrelationId.Should().Be("corr-from-envelope");
    }

    [Fact]
    public async Task A_skipped_duplicate_is_information_and_a_failure_is_a_warning()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var consumer = new WelcomeMailConsumer(Store(), logger) { ThrowOnConsume = true };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning);

        consumer.ThrowOnConsume = false;
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information)
            .Which.Message.Should().Contain(@event.EventId.ToString());
    }

    private static async Task<Exception?> Capture(Task task)
    {
        try { await task; return null; }
        catch (Exception ex) { return ex; }
    }
}
