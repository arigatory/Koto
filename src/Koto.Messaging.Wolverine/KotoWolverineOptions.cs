namespace Koto.Messaging.Wolverine;

/// <summary>Configuration options for <c>Koto.Messaging.Wolverine</c>.</summary>
public sealed class KotoWolverineOptions
{
    /// <summary>
    /// Timeout for request/reply commands sent via <c>IIntegrationCommandDispatcher</c>.
    /// Defaults to 30 seconds.
    /// </summary>
    public TimeSpan RequestReplyTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a processed message is remembered: a copy that arrives within this window is skipped.
    /// Defaults to 24 hours.
    /// </summary>
    public TimeSpan IdempotencyWindow { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long a claim of a message that is neither completed nor released (the process died mid-way) blocks
    /// other copies. Longer than the slowest consumer, shorter than the retry chain of <c>UseKotoKafka</c>
    /// (about 100 seconds), so the last retry of a copy can take over. Defaults to 1 minute.
    /// </summary>
    public TimeSpan IdempotencyClaimTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Outside the <c>Development</c> environment the host refuses to start with the in-memory
    /// <c>IProcessedMessageStore</c>: its state is per process and lost on restart, so duplicates get through after a
    /// restart or a partition rebalance. Set to <c>true</c> to choose it on purpose (a single-instance worker, a test host);
    /// otherwise register a durable store (<c>AddPostgresProcessedMessageStore</c>). Defaults to <c>false</c>.
    /// </summary>
    public bool AllowInMemoryProcessedMessageStore { get; set; }

    /// <summary>
    /// The most entries the in-memory store keeps; the oldest are dropped first. Defaults to 100 000.
    /// </summary>
    public int InMemoryStoreCapacity { get; set; } = 100_000;
}
