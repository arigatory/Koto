using System.Data.Common;
using Wolverine;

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
/// Wolverine envelope). A claim left by the same holder is taken over at once: Wolverine runs the attempts of one copy one
/// after another, so the earlier attempt is over (its commit failed, or its release did). A claim of another holder that
/// is neither completed nor released blocks other copies for <see cref="KotoWolverineOptions.IdempotencyClaimTimeout"/>
/// after its last renewal (<see cref="RenewAsync"/>); a completed entry is kept for
/// <see cref="KotoWolverineOptions.IdempotencyWindow"/>.
/// </para>
/// <para>
/// The completion goes into the database transaction that commits the work when there is one the store can write in
/// (<see cref="TransactionOf"/>, <see cref="TryCompleteInTransactionAsync"/>): the work and the mark are committed or
/// rolled back together. Otherwise <see cref="CompleteAsync"/> writes it after the work, and a crash in between means the
/// work runs again (at-least-once).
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
    /// The open database transaction of the message being handled that this store can write in: the transaction
    /// Wolverine holds around a handler (<c>AutoApplyTransactions()</c>, <c>[Transactional]</c>) when it is in the store's
    /// database. <c>null</c> when there is none.
    /// </summary>
    DbTransaction? TransactionOf(IMessageContext context);

    /// <summary>
    /// Marks the message processed inside <paramref name="transaction"/>, so the mark commits or rolls back with the
    /// work. <c>false</c>: the store cannot write in this transaction (another database, or the store keeps no data in
    /// one); call <see cref="CompleteAsync"/> after the commit instead.
    /// </summary>
    /// <exception cref="InvalidOperationException">The claim of <paramref name="holder"/> was taken over by another copy;
    /// the transaction must not commit.</exception>
    Task<bool> TryCompleteInTransactionAsync(
        string consumer, Guid messageId, Guid holder, DbTransaction transaction, CancellationToken ct = default);

    /// <summary>Marks a claimed message as processed on its own: later copies get <see cref="MessageClaim.AlreadyProcessed"/>.</summary>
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
