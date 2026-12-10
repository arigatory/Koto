using System.Diagnostics;
using Koto.Application;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Base class for integration event consumers: idempotency per consumer, correlation from the incoming message,
/// metrics. An exception from <see cref="ConsumeAsync"/> goes to Wolverine's retry policy and, after the last attempt,
/// to the dead letter queue; Wolverine logs it.
/// </summary>
/// <remarks>
/// <para>
/// Idempotency key: <c>(consumer type, EventId)</c> (ADR-031, ADR-037). The consumer claims the event before
/// <see cref="ConsumeAsync"/> (atomically: of two parallel copies one wins; the other waits for it), renews the claim
/// while the work runs, and marks the event processed with the work:
/// </para>
/// <list type="bullet">
///   <item>When Wolverine holds a database transaction around the consumer (<c>AutoApplyTransactions()</c> or
///   <c>[Transactional]</c>, EF Core and <c>AddPostgresProcessedMessageStore</c> on the same database), the mark is
///   written in that transaction: the work and the mark commit together, and a failed commit leaves the event
///   unprocessed for Wolverine's retry. Exactly once with respect to the database.</item>
///   <item>Otherwise (the consumer sends a command through the dispatcher, calls another service, or the store is in
///   memory) the mark is written after <see cref="ConsumeAsync"/> returns. If the process dies in between, the claim
///   expires (<see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>) and the event is processed again: at least
///   once. Work that must happen exactly once then needs a business key with a unique constraint.</item>
/// </list>
/// <para>
/// The key includes the consumer's full type name: renaming or moving the class starts its deduplication over.
/// </para>
/// </remarks>
/// <typeparam name="TEvent">The integration event type to handle.</typeparam>
public abstract class IntegrationEventConsumerBase<TEvent>
    where TEvent : IIntegrationEvent
{
    private static readonly string _eventType = typeof(TEvent).Name;

    // A copy that finds another copy at work waits for it this long before it hands the message back to Wolverine.
    private static readonly TimeSpan _longestWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _firstPause = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _longestPause = TimeSpan.FromSeconds(1);
    private const int CompletionAttempts = 3;

    private readonly IProcessedMessageStore _store;
    private readonly ILogger _logger;
    private readonly string _consumer;

    /// <summary>Initializes a new consumer with the required dependencies.</summary>
    protected IntegrationEventConsumerBase(
        IProcessedMessageStore store,
        ILogger<IntegrationEventConsumerBase<TEvent>> logger)
    {
        _store = store;
        _logger = logger;
        _consumer = GetType().FullName ?? GetType().Name;
    }

    /// <summary>
    /// Wolverine-discovered handler method: claims the event for this consumer, delegates to
    /// <see cref="ConsumeAsync"/>, then marks it processed (or releases it and re-throws on failure).
    /// </summary>
    public async Task HandleAsync(TEvent @event, IMessageContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(context);
        var envelope = context.Envelope
            ?? throw new InvalidOperationException($"{_consumer} handles {_eventType} only as an incoming message.");

        // The producer's correlation travels in the message headers (Kafka `correlation-id`).
        WolverineCorrelation.Adopt(envelope.CorrelationId);
        var eventId = @event.EventId;
        var holder = envelope.Id;

        if (!await ClaimAsync(eventId, holder, ct).ConfigureAwait(false))
            return;

        try
        {
            ConsumerLog.Handling(_logger, _eventType, eventId, _consumer);
            var renewal = new ClaimRenewal(_store, _consumer, eventId, holder, _logger);
            await using (renewal.ConfigureAwait(false))
                await ConsumeAsync(@event, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await ReleaseAsync(eventId, holder).ConfigureAwait(false);
            ConsumerTelemetry.Consumed(_consumer, _eventType, "exception");
            throw; // Wolverine logs it, retries, then moves the message to the dead letter queue
        }

        await MarkProcessedAsync(eventId, holder, context, ct).ConfigureAwait(false);
        ConsumerLog.Handled(_logger, _eventType, eventId, _consumer);
        ConsumerTelemetry.Consumed(_consumer, _eventType, "success");
    }

    /// <summary>Implement domain-specific handling for <paramref name="event"/>.</summary>
    protected abstract Task ConsumeAsync(TEvent @event, CancellationToken ct);

    // true: this copy does the work. false: the event is already processed. A copy that finds another one at work waits
    // for its outcome instead of failing at once: a duplicate is the normal case, not an error for Wolverine's log.
    private async Task<bool> ClaimAsync(Guid eventId, Guid holder, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        var longestWait = _store.ClaimTimeout < _longestWait ? _store.ClaimTimeout : _longestWait;
        var pause = _firstPause;
        while (true)
        {
            switch (await _store.TryClaimAsync(_consumer, eventId, holder, ct).ConfigureAwait(false))
            {
                case MessageClaim.Claimed:
                    return true;
                case MessageClaim.AlreadyProcessed:
                    ConsumerLog.Duplicate(_logger, _eventType, eventId, _consumer);
                    ConsumerTelemetry.Duplicate(_consumer, _eventType);
                    return false;
            }

            if (waited.Elapsed >= longestWait)
            {
                ConsumerLog.InProgress(_logger, _eventType, eventId, _consumer);
                ConsumerTelemetry.Consumed(_consumer, _eventType, "in-progress");
                throw new MessageInProgressException(_consumer, eventId);
            }

            ConsumerLog.Waiting(_logger, _eventType, eventId, _consumer);
            await Task.Delay(pause, ct).ConfigureAwait(false);
            pause = pause * 2 < _longestPause ? pause * 2 : _longestPause;
        }
    }

    private async Task MarkProcessedAsync(Guid eventId, Guid holder, IMessageContext context, CancellationToken ct)
    {
        // In Wolverine's transaction: the mark commits with the work, or neither does. A failure here (another copy took
        // the claim over) fails the message, so Wolverine rolls the work back.
        if (_store.TransactionOf(context) is { } transaction
            && await _store.TryCompleteInTransactionAsync(_consumer, eventId, holder, transaction, ct).ConfigureAwait(false))
            return;

        // The work is done. A mark that cannot be written must not make Wolverine run the work again: a few attempts,
        // then an error in the log and an ordinary end of the message.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _store.CompleteAsync(_consumer, eventId, holder, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < CompletionAttempts)
            {
                ConsumerLog.CompletionRetried(_logger, ex, _eventType, eventId, _consumer, attempt);
                await Task.Delay(_firstPause * attempt, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ConsumerLog.CompletionFailed(_logger, ex, _eventType, eventId, _consumer);
                return;
            }
        }
    }

    // The exception of the work is what Wolverine must see; a release that fails is only logged (the next attempt of
    // this copy takes its claim over anyway, other copies wait for the claim to expire).
    private async Task ReleaseAsync(Guid eventId, Guid holder)
    {
        try
        {
            // Not the caller's token: the release must happen even when the host is stopping.
            await _store.ReleaseAsync(_consumer, eventId, holder, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConsumerLog.ReleaseFailed(_logger, ex, _eventType, eventId, _consumer);
        }
    }

    /// <summary>Renews the claim while the work runs, so a long consumer keeps its claim (N15).</summary>
    private sealed class ClaimRenewal : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public ClaimRenewal(IProcessedMessageStore store, string consumer, Guid eventId, Guid holder, ILogger logger)
        {
            var period = store.ClaimTimeout / 3;
            _loop = period <= TimeSpan.Zero ? Task.CompletedTask : RenewAsync(store, consumer, eventId, holder, logger, period);
        }

        private async Task RenewAsync(
            IProcessedMessageStore store, string consumer, Guid eventId, Guid holder, ILogger logger, TimeSpan period)
        {
            using var timer = new PeriodicTimer(period);
            try
            {
                while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await store.RenewAsync(consumer, eventId, holder, _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!_stop.IsCancellationRequested)
                    {
                        ConsumerLog.RenewalFailed(logger, ex, _eventType, eventId, consumer);
                    }
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                // The work has ended.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A renewal interrupted by the end of the work.
            }

            _stop.Dispose();
        }
    }
}
