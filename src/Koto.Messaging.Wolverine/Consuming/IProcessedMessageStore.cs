namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Deduplication state of idempotent consumers. The key is the pair <c>(consumer, message id)</c>: two consumers
/// of one event in one service are independent. A consumer <b>claims</b> a message before its work, <b>completes</b>
/// it after, and <b>releases</b> it when the work failed, so a retry can claim it again.
/// </summary>
/// <remarks>
/// The claim is atomic: of two parallel copies of one message exactly one gets <see cref="MessageClaim.Claimed"/>.
/// A claim that is neither completed nor released (the process died) expires after
/// <see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>; a completed entry is kept for
/// <see cref="KotoWolverineOptions.IdempotencyWindow"/>.
/// </remarks>
public interface IProcessedMessageStore
{
    /// <summary>Atomically claims <paramref name="messageId"/> for <paramref name="consumer"/>.</summary>
    Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, CancellationToken ct = default);

    /// <summary>Marks a claimed message as processed: later copies get <see cref="MessageClaim.AlreadyProcessed"/>.</summary>
    Task CompleteAsync(string consumer, Guid messageId, CancellationToken ct = default);

    /// <summary>Drops an unfinished claim after a failure, so the retry can claim the message again.</summary>
    Task ReleaseAsync(string consumer, Guid messageId, CancellationToken ct = default);
}

/// <summary>The answer of <see cref="IProcessedMessageStore.TryClaimAsync"/>.</summary>
public enum MessageClaim
{
    /// <summary>The caller owns the message now: do the work, then complete or release.</summary>
    Claimed,

    /// <summary>This consumer has already processed the message: skip it.</summary>
    AlreadyProcessed,

    /// <summary>Another copy of the message is being processed right now: retry later.</summary>
    InProgress,
}
