using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Wolverine;

namespace Koto.Messaging.Wolverine.Tests;

public class IntegrationEventConsumerBaseTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────────

    public sealed record UserRegistered(string Name) : IntegrationEvent;

    public sealed record Welcome(string Name) : ICommand;

    /// <summary>Stands in for the command pipeline: records the commands, can be slow, fail or refuse.</summary>
    private sealed class FakeDispatcher : ICqrsDispatcher
    {
        public List<ICommandBase> Sent { get; } = [];
        public bool Throw { get; set; }
        public bool ThrowThroughLoggingBehavior { get; set; }
        public bool Refuse { get; set; }
        public bool GiveUpOnConflict { get; set; }
        public bool NotYet { get; set; }
        public TimeSpan Delay { get; set; }
        public string? SeenCorrelationId { get; private set; }

        public async Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default)
        {
            SeenCorrelationId = CorrelationContext.Current;
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (Throw) throw new InvalidOperationException("consumer failure");
            if (ThrowThroughLoggingBehavior)
            {
                // The command pipeline with AddLoggingBehavior(): the behavior logs the exception and rethrows it.
                return await new LoggingBehavior<Welcome, AppResult>(NullLogger<LoggingBehavior<Welcome, AppResult>>.Instance)
                    .HandleAsync((Welcome)command, () => throw new InvalidOperationException("commit failure"), ct);
            }

            lock (Sent) Sent.Add(command);
            if (GiveUpOnConflict) return new AggregateConflict(3);
            if (NotYet) return new UserNotYetKnown();
            return Refuse ? new TestError() : AppResult.Ok;
        }

        public Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed record TestError() : Koto.Domain.Error("tests.welcome.refused", "Refused.");

    private sealed record UserNotYetKnown() : Koto.Domain.Error("tests.user.not-yet-known", "The user has not arrived yet.");

    /// <summary>The event can come before its prerequisite: that refusal means "too early", the others are answers.</summary>
    private sealed class EarlyConsumer(FakeDispatcher dispatcher, IProcessedMessageStore store)
        : IntegrationEventConsumerBase<UserRegistered>(dispatcher, store, NullLogger<IntegrationEventConsumerBase<UserRegistered>>.Instance)
    {
        protected override ValueTask<ICommandBase> ToCommandAsync(UserRegistered @event, CancellationToken ct) => new(new Welcome(@event.Name));

        protected override bool IsTooEarly(IReadOnlyList<Koto.Domain.Error> errors) => errors.Any(e => e is UserNotYetKnown);
    }

    private sealed class WelcomeMailConsumer : IntegrationEventConsumerBase<UserRegistered>
    {
        public WelcomeMailConsumer(IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<UserRegistered>>? logger = null)
            : this(new FakeDispatcher(), store, logger)
        {
        }

        private WelcomeMailConsumer(
            FakeDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<UserRegistered>>? logger)
            : base(dispatcher, store, logger ?? NullLogger<IntegrationEventConsumerBase<UserRegistered>>.Instance) =>
            Dispatcher = dispatcher;

        private FakeDispatcher Dispatcher { get; }

        public List<ICommandBase> Handled => Dispatcher.Sent;
        public bool ThrowOnConsume { get => Dispatcher.Throw; set => Dispatcher.Throw = value; }
        public bool Refuse { get => Dispatcher.Refuse; set => Dispatcher.Refuse = value; }
        public bool GiveUpOnConflict { get => Dispatcher.GiveUpOnConflict; set => Dispatcher.GiveUpOnConflict = value; }
        public TimeSpan Delay { get => Dispatcher.Delay; set => Dispatcher.Delay = value; }
        public string? SeenCorrelationId => Dispatcher.SeenCorrelationId;

        protected override ValueTask<ICommandBase> ToCommandAsync(UserRegistered @event, CancellationToken ct) => new(new Welcome(@event.Name));
    }

    private sealed class WalletConsumer(IProcessedMessageStore store)
        : IntegrationEventConsumerBase<UserRegistered>(new FakeDispatcher(), store, NullLogger<IntegrationEventConsumerBase<UserRegistered>>.Instance)
    {
        public int Handled { get; private set; }

        protected override ValueTask<ICommandBase> ToCommandAsync(UserRegistered @event, CancellationToken ct)
        {
            Handled++;
            return new(new Welcome(@event.Name));
        }
    }

    public sealed record Refuse(string Name) : ICommand;

    /// <summary>The consumer of a saga (owner decision 5.2): a call to another system, then the command with its outcome.</summary>
    private sealed class HoldConsumer(FakeDispatcher dispatcher, IProcessedMessageStore store, bool walletFails)
        : IntegrationEventConsumerBase<UserRegistered>(dispatcher, store, NullLogger<IntegrationEventConsumerBase<UserRegistered>>.Instance)
    {
        public List<Guid> Calls { get; } = [];

        protected override async ValueTask<ICommandBase> ToCommandAsync(UserRegistered @event, CancellationToken ct)
        {
            await Task.Delay(20, ct);   // the wallet answers
            Calls.Add(@event.EventId);
            return walletFails ? new Refuse(@event.Name) : new Welcome(@event.Name);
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

    private static InMemoryProcessedMessageStore Store(TimeSpan? claimTimeout = null) =>
        new(Options.Create(new KotoWolverineOptions { IdempotencyClaimTimeout = claimTimeout ?? TimeSpan.FromMinutes(1) }));

    // One delivered copy: Wolverine hands the consumer the message context of its envelope.
    private static IMessageContext EnvelopeFor(UserRegistered e, string? correlationId = null)
    {
        var context = Substitute.For<IMessageContext>();
        context.Envelope.Returns(new global::Wolverine.Envelope(e) { CorrelationId = correlationId });
        return context;
    }

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_new_event_is_consumed_once_and_a_redelivery_is_skipped()
    {
        var consumer = new WelcomeMailConsumer(Store());
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        consumer.Handled.Should().ContainSingle().Which.Should().Be(new Welcome("ann"));
    }

    // Owner decision 5.2: ToCommandAsync calls another system before the command; a redelivery calls it no more.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_consumer_calls_another_system_then_sends_the_outcome_once(bool walletFails)
    {
        var dispatcher = new FakeDispatcher();
        var consumer = new HoldConsumer(dispatcher, Store(), walletFails);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        consumer.Calls.Should().Equal(@event.EventId);
        dispatcher.Sent.Should().ContainSingle().Which.Should().Be(walletFails ? new Refuse("ann") : new Welcome("ann"));
    }

    // Owner's decision 3 of round 3: "too early" is retried by Wolverine's policy without a mark; other refusals are final.
    [Fact]
    public async Task A_refusal_the_consumer_calls_too_early_is_retried_and_leaves_no_mark()
    {
        var dispatcher = new FakeDispatcher { NotYet = true };
        var store = Store();
        var consumer = new EarlyConsumer(dispatcher, store);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var failure = await Capture(consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None));
        failure!.GetType().Name.Should().Be("NotAnsweredYetException", "Koto logs it at Warning, without a stack");
        failure.Message.Should().Contain("tests.user.not-yet-known");

        dispatcher.NotYet = false;   // the prerequisite has arrived
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        dispatcher.Sent.Should().HaveCount(2, "the early attempt left no mark; the retry did the work and marked it once");

        var refused = new EarlyConsumer(new FakeDispatcher { Refuse = true }, store);
        var other = new UserRegistered("bob") { OccurredAt = DateTimeOffset.UnixEpoch };
        await refused.HandleAsync(other, EnvelopeFor(other), CancellationToken.None);   // an ordinary refusal stays final
    }

    // A command that gave up on write conflicts did not answer: the event must come back, not be marked consumed.
    // Logged at Warning without a stack (probe4-consumer 5), like "too early".
    [Fact]
    public async Task A_command_that_gave_up_on_conflicts_is_retried_not_marked_consumed()
    {
        var consumer = new WelcomeMailConsumer(Store()) { GiveUpOnConflict = true };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var failure = await Capture(consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None));
        failure!.GetType().Name.Should().Be("NotAnsweredYetException");
        failure.Message.Should().Contain("general.aggregate.conflict");

        consumer.GiveUpOnConflict = false;
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        consumer.Handled.Should().HaveCount(2, "the retry runs the command again: the claim was released, nothing was marked");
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
        wallet.Handled.Should().Be(1);
    }

    // runtime I8, probe-b I6: "check → consume → mark" let two parallel copies both through.
    // reprobe-b N7: the copy cut off by deduplication was a `fail:` in Wolverine's log; now it waits for the other copy
    // and is skipped quietly.
    [Fact]
    public async Task Two_parallel_copies_of_one_event_are_consumed_once_and_the_second_is_skipped_quietly()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var consumer = new WelcomeMailConsumer(Store(), logger) { Delay = TimeSpan.FromMilliseconds(200) };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var first = consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        var second = consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        var outcomes = await Task.WhenAll(Capture(first), Capture(second));

        consumer.Handled.Should().ContainSingle();
        outcomes.Should().OnlyContain(e => e == null);
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    // probe3-b: the copy that kept meeting the other one at work was a `fail:` with a stack trace (MessageInProgressException).
    // Now it is put back for later without an exception and with an Information line.
    [Fact]
    public async Task A_copy_that_waits_longer_than_the_claim_timeout_comes_back_later_without_an_error()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var store = Store(claimTimeout: TimeSpan.FromMilliseconds(300));
        var slow = new WelcomeMailConsumer(store, logger) { Delay = TimeSpan.FromSeconds(1) };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var first = slow.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await Task.Delay(50);
        var copy = EnvelopeFor(@event);
        var second = await Capture(slow.HandleAsync(@event, copy, CancellationToken.None));
        await first;

        second.Should().BeNull();
        await copy.Received(1).ReScheduleCurrentAsync(Arg.Any<DateTimeOffset>());
        slow.Handled.Should().ContainSingle();
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    // ADR-042: a refusal is the command's answer, not a failure: the event is consumed (no retry) and the refusal is a Warning.
    [Fact]
    public async Task A_refused_command_consumes_the_event_and_is_logged_as_a_warning()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var store = Store();
        var consumer = new WelcomeMailConsumer(store, logger) { Refuse = true };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        (await store.TryClaimAsync(consumer.GetType().FullName!, @event.EventId, Guid.NewGuid()))
            .Should().Be(MessageClaim.AlreadyProcessed);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("tests.welcome.refused");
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

    // reprobe-b N7: every failure of a consumer was logged twice, a Koto `warn` and Wolverine's `fail`. probe4-consumer 5:
    // the consumer logs it once, at Error with the exception; Wolverine logs the attempt at Debug (ConsumerFailureLog).
    [Fact]
    public async Task A_skipped_duplicate_is_information_and_a_failure_is_one_error_of_the_consumer()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var consumer = new WelcomeMailConsumer(Store(), logger) { ThrowOnConsume = true };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();
        logger.Entries.Where(e => e.Level > LogLevel.Debug).Should().ContainSingle()
            .Which.Level.Should().Be(LogLevel.Error);
        logger.Entries.Clear();

        consumer.ThrowOnConsume = false;
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information)
            .Which.Message.Should().Contain(@event.EventId.ToString());
    }

    // Owner decision C11: when the command's exception went through LoggingBehavior, the behavior wrote it at Error; the
    // consumer does not write it again (one Error line for a failed commit), only a Debug line without the exception.
    [Fact]
    public async Task An_exception_the_logging_behavior_wrote_is_not_written_again_by_the_consumer()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var dispatcher = new FakeDispatcher { ThrowThroughLoggingBehavior = true };
        var consumer = new ConsumerWithLog(dispatcher, Store(), logger);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit failure");
        logger.Entries.Should().OnlyContain(e => e.Level == LogLevel.Debug);
        logger.Entries.Should().Contain(e => e.Message.Contains("LoggingBehavior", StringComparison.Ordinal));
    }

    // What follows a failed attempt is the retry policy's word, and a service may have a rule of its own for an
    // exception type (OnException<PartnerDidNotAnswerException>().Discard()): the consumer's line promises nothing,
    // it names the default. Both lines: the consumer's own Error (2014) and the Debug one next to LoggingBehavior (2015).
    [Theory]
    [InlineData(false, LogLevel.Error)]
    [InlineData(true, LogLevel.Debug)]
    public async Task A_failed_attempt_says_the_retry_policy_decides_what_follows_and_names_the_default(
        bool throughLoggingBehavior, LogLevel level)
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var dispatcher = new FakeDispatcher { Throw = !throughLoggingBehavior, ThrowThroughLoggingBehavior = throughLoggingBehavior };
        var consumer = new ConsumerWithLog(dispatcher, Store(), logger);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var line = logger.Entries.Should().ContainSingle(e => e.Message.Contains("failed on", StringComparison.Ordinal)).Which;
        line.Level.Should().Be(level);
        line.Message.Should()
            .EndWith("the retry policy decides what follows: by default the event is retried, then moved to the dead letter queue")
            .And.NotContain("will be");
    }

    private sealed class ConsumerWithLog(
        FakeDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<UserRegistered>> logger)
        : IntegrationEventConsumerBase<UserRegistered>(dispatcher, store, logger)
    {
        protected override ValueTask<ICommandBase> ToCommandAsync(UserRegistered @event, CancellationToken ct) => new(new Welcome(@event.Name));
    }

    // ── Trouble with the deduplication state (rereview-runtime N14, N15) ──

    private sealed class FlakyStore(InMemoryProcessedMessageStore inner) : IProcessedMessageStore
    {
        public bool FailCompletion { get; set; }
        public bool FailRelease { get; set; }
        public int Completions;
        public int Releases;
        public int Renewals;

        public TimeSpan ClaimTimeout => inner.ClaimTimeout;
        public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default) =>
            inner.TryClaimAsync(consumer, messageId, holder, ct);
        public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Renewals);
            return inner.RenewAsync(consumer, messageId, holder, ct);
        }
        public Task<bool> TryCompleteInTransactionAsync(string consumer, Guid messageId, Guid holder,
            System.Data.Common.DbTransaction transaction, CancellationToken ct = default) => Task.FromResult(false);
        public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Completions);
            return FailCompletion
                ? throw new InvalidOperationException("the database is gone")
                : inner.CompleteAsync(consumer, messageId, holder, ct);
        }
        public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Releases);
            return FailRelease
                ? throw new InvalidOperationException("the database is gone")
                : inner.ReleaseAsync(consumer, messageId, holder, ct);
        }
    }

    // N14: a failed completion released the claim and Wolverine's retry did the work again.
    [Fact]
    public async Task A_completion_that_fails_after_the_work_does_not_make_the_work_run_again()
    {
        var logger = new RecordingLogger<IntegrationEventConsumerBase<UserRegistered>>();
        var store = new FlakyStore(Store()) { FailCompletion = true };
        var consumer = new WelcomeMailConsumer(store, logger);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        await act.Should().NotThrowAsync();
        consumer.Handled.Should().ContainSingle();
        store.Completions.Should().Be(3);
        store.Releases.Should().Be(0);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error);
    }

    // N14: a release that failed as well replaced the consumer's exception.
    [Fact]
    public async Task A_release_that_fails_keeps_the_exception_of_the_consumer()
    {
        var store = new FlakyStore(Store()) { FailRelease = true };
        var consumer = new WelcomeMailConsumer(store) { ThrowOnConsume = true };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var act = () => consumer.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("consumer failure");
    }

    // N15: a consumer slower than IdempotencyClaimTimeout handed the event to a parallel copy.
    [Fact]
    public async Task A_long_consumer_renews_its_claim_and_a_parallel_copy_does_not_take_it()
    {
        var store = new FlakyStore(Store(claimTimeout: TimeSpan.FromMilliseconds(300)));
        var slow = new WelcomeMailConsumer(store) { Delay = TimeSpan.FromSeconds(1) };
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };

        var first = slow.HandleAsync(@event, EnvelopeFor(@event), CancellationToken.None);
        await Task.Delay(500);
        (await store.TryClaimAsync(slow.GetType().FullName!, @event.EventId, Guid.NewGuid()))
            .Should().Be(MessageClaim.InProgress);
        await first;

        store.Renewals.Should().BeGreaterThanOrEqualTo(2);
        slow.Handled.Should().ContainSingle();
    }

    // Wolverine runs the attempts of one copy one after another, and a failed attempt releases its claim. When the release
    // itself failed, the retry of the same copy takes the claim over once it has missed its renewals (half the claim
    // timeout), not at once: a live claim with the same envelope id may belong to another copy (probe4-consumer 3).
    [Fact]
    public async Task The_retry_of_a_copy_whose_release_failed_takes_its_claim_over_after_half_the_timeout()
    {
        var store = Store(TimeSpan.FromMilliseconds(600));
        var consumer = new WelcomeMailConsumer(store);
        var @event = new UserRegistered("ann") { OccurredAt = DateTimeOffset.UnixEpoch };
        var copy = EnvelopeFor(@event);
        (await store.TryClaimAsync(consumer.GetType().FullName!, @event.EventId, copy.Envelope!.Id))
            .Should().Be(MessageClaim.Claimed);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await consumer.HandleAsync(@event, copy, CancellationToken.None);

        consumer.Handled.Should().ContainSingle();
        watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250)).And.BeLessThan(TimeSpan.FromSeconds(2));
    }

    private static async Task<Exception?> Capture(Task task)
    {
        try { await task; return null; }
        catch (Exception ex) { return ex; }
    }
}
