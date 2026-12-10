using Microsoft.Extensions.Logging;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Renews a claim while the work runs, so a long consumer keeps it (N15): three times per
/// <see cref="IProcessedMessageStore.ClaimTimeout"/>. Used by <see cref="IntegrationEventConsumerBase{TEvent}"/> and
/// <c>DomainEventHandler&lt;TEvent&gt;</c>.
/// </summary>
internal sealed class ClaimRenewal : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public ClaimRenewal(IProcessedMessageStore store, string consumer, string eventType, Guid eventId, Guid holder, ILogger logger)
    {
        var period = store.ClaimTimeout / 3;
        _loop = period <= TimeSpan.Zero ? Task.CompletedTask : RenewAsync(store, consumer, eventType, eventId, holder, logger, period);
    }

    private async Task RenewAsync(
        IProcessedMessageStore store, string consumer, string eventType, Guid eventId, Guid holder, ILogger logger, TimeSpan period)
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
                    ConsumerLog.RenewalFailed(logger, ex, eventType, eventId, consumer);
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
