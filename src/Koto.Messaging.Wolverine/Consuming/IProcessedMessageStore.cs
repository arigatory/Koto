using System.Data.Common;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Deduplication state of idempotent consumers (ADR-031, ADR-037). The key is the pair <c>(consumer, message id)</c>:
/// two consumers of one event in one service are independent. A consumer <b>claims</b> a message before its work,
/// <b>completes</b> it with the work, and <b>releases</b> it when the work failed, so a retry can claim it again.
/// </summary>
/// <remarks>
/// <para>
/// The claim is atomic: of two parallel copies of one message exactly one gets <see cref="MessageClaim.Claimed"/>.
/// Each claim names its <c>holder</c>: the copy being handled (<c>IntegrationEventConsumerBase</c> passes the id of the
/// Wolverine envelope). A claim that is neither completed nor released blocks other copies for
/// <see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/> after its last renewal (<see cref="RenewAsync"/>), and
/// copies of the same holder for half of it: two copies may share an envelope id (a durable inbox recovered by another
/// node while the first one still works), so only a claim that missed its renewals — an earlier attempt whose release
/// failed — is taken over by its holder. A completed entry is kept for
/// <see cref="KotoWolverineOptions.IdempotencyWindow"/>.
/// </para>
/// <para>
/// The work of a consumer is one command (ADR-042). The completion goes into the transaction of that command, right
/// before it commits (<see cref="TryCompleteInTransactionAsync"/>): the work and the mark commit or roll back together.
/// A store that cannot write in the command's transaction (the in-memory one) answers <c>false</c>, and
/// <see cref="CompleteAsync"/> writes the mark after the commit: a crash in between means the work runs again
/// (at-least-once). The mark is never written before the commit.
/// </para>
/// </remarks>
public interface IProcessedMessageStore
{
    /// <summary>
    /// How long a claim lives after its last renewal (<see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>). The
    /// consumer renews its claim three times per period while its work runs.
    /// </summary>
    TimeSpan ClaimTimeout { get; }

    /// <summary>Atomically claims <paramref name="messageId"/> for <paramref name="consumer"/> on behalf of <paramref name="holder"/>.</summary>
    Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);

    /// <summary>Extends the claim of <paramref name="holder"/> while its work is still running.</summary>
    Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);

    /// <summary>
    /// Marks the message processed inside <paramref name="transaction"/>, the transaction of the consumer's command, so
    /// the mark commits or rolls back with the work. May run again for a repeated commit. <c>false</c>: the store keeps
    /// no data in a database transaction; <see cref="CompleteAsync"/> writes the mark after the commit instead.
    /// </summary>
    /// <exception cref="InvalidOperationException">The claim of <paramref name="holder"/> is not in this transaction's
    /// database (it was taken over by another copy, or the store is in another database than the command); the
    /// transaction must not commit.</exception>
    Task<bool> TryCompleteInTransactionAsync(
        string consumer, Guid messageId, Guid holder, DbTransaction transaction, CancellationToken ct = default);

    /// <summary>
    /// Marks a claimed message as processed on its own, after the work committed (or refused): later copies get
    /// <see cref="MessageClaim.AlreadyProcessed"/>. Does nothing when the message is already marked.
    /// </summary>
    Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);

    /// <summary>Drops an unfinished claim of <paramref name="holder"/> after a failure, so another copy can claim the message at once.</summary>
    Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);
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
