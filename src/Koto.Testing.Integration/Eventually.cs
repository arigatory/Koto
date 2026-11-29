namespace Koto.Testing.Integration;

/// <summary>
/// Waits for an asynchronous effect (consumer, projection, saga) with polling.
/// The named "what we are waiting for" goes into the timeout message — diagnostics instead of guessing.
/// </summary>
public static class Eventually
{
    /// <summary>Default polling interval.</summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Polls <paramref name="probe"/> until it succeeds; on timeout throws <see cref="TimeoutException"/> with the <paramref name="what"/> text.</summary>
    public static async Task AssertAsync(
        Func<Task<bool>> probe, TimeSpan timeout, string what, TimeSpan? pollInterval = null)
    {
        var interval = pollInterval ?? DefaultPollInterval;
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await probe().ConfigureAwait(false))
                return;
            await Task.Delay(interval).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out after {timeout} waiting for: {what}");
    }
}
