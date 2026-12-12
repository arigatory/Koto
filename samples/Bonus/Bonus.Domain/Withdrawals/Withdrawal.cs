using System.Linq.Expressions;
using Bonus.Domain.Accounts;
using Koto.Domain;

namespace Bonus.Domain.Withdrawals;

public sealed record WithdrawalId(Guid Value) : StronglyTypedId<Guid>(Value);

/// <summary>What the partner turns the points into. It decides what the deadline may do.</summary>
public enum Reward
{
    /// <summary>Miles: the partner cancels a credit by its key and then refuses a later credit under that key.</summary>
    Miles,

    /// <summary>A gift card: the member has it at once and the partner cannot take it back.</summary>
    GiftCard,
}

#region snippet:saga-aggregate
#region snippet:saga-states
public enum WithdrawalStatus
{
    /// <summary>The points have left the account; the partner has not answered yet.</summary>
    AwaitingPartner,

    /// <summary>The deadline has passed and the partner is asked to cancel. Nothing has come back yet.</summary>
    Cancelling,

    Credited,
    Refused,
}
#endregion

/// <summary>
/// Points that leave the account for the partner's programme. Its id comes from the client and is the key of every call
/// to the partner. What the partner may already have given the member comes back only after it confirmed the cancellation.
/// </summary>
public sealed class Withdrawal : AggregateRoot<WithdrawalId>
{
    /// <summary>A withdrawal waits this long for the partner's answer.</summary>
    public static readonly TimeSpan PartnerDeadline = TimeSpan.FromMinutes(2);

    /// <summary>The reason of a withdrawal the partner cancelled after the deadline.</summary>
    public const string DeadlinePassed = "bonus.withdrawal.deadline-passed";

    private Withdrawal(WithdrawalId id, AccountId accountId, int points, Reward reward, DateTimeOffset requestedAt) : base(id)
    {
        AccountId = accountId;
        Points = points;
        Reward = reward;
        RequestedAt = requestedAt;
        Status = WithdrawalStatus.AwaitingPartner;
    }

    private Withdrawal() { }

    public AccountId AccountId { get; private set; } = null!;
    public int Points { get; private set; }
    public Reward Reward { get; private set; }
    public DateTimeOffset RequestedAt { get; private set; }
    public WithdrawalStatus Status { get; private set; }
    public string? RefusalReason { get; private set; }

    /// <summary>What still waits for the partner. The job reads exactly these, so a state left out here would wait for ever.</summary>
    public static readonly Expression<Func<Withdrawal, bool>> WaitsForThePartner =
        withdrawal => withdrawal.Status == WithdrawalStatus.AwaitingPartner || withdrawal.Status == WithdrawalStatus.Cancelling;

    public static bool DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now) => now - requestedAt > PartnerDeadline;

    /// <summary>Whether the partner can take back what it credited: miles yes, a gift card no.</summary>
    public static bool CanBeCancelled(Reward reward) => reward == Reward.Miles;

    public static Withdrawal Request(WithdrawalId id, AccountId accountId, Points points, Reward reward, DateTimeOffset now)
    {
        var withdrawal = new Withdrawal(id, accountId, points.Count, reward, requestedAt: now);
        withdrawal.AddDomainEvent(new WithdrawalRequestedDomainEvent(id, accountId, points, reward, now));
        return withdrawal;
    }

    /// <summary>The same request again is fine: it was already taken. The same id for another request is refused.</summary>
    public Result AcceptRepeat(AccountId accountId, int points, Reward reward)
    {
        if (AccountId != accountId || Points != points || Reward != reward) return new WithdrawalAlreadyRequestedDifferently(Id);

        return Result.Ok;
    }

    /// <summary>The partner credited the points. While cancelling, only the answer to the cancellation decides.</summary>
    public Result ConfirmCredit()
    {
        if (Status == WithdrawalStatus.AwaitingPartner) Status = WithdrawalStatus.Credited;
        return Result.Ok;
    }

    /// <summary>The partner refused with a code of its own: it credited nothing under this key and never will. The points come back.</summary>
    public Result Refuse(string reason)
    {
        if (Status == WithdrawalStatus.Credited) return new WithdrawalAlreadyCredited(Id);

        if (Status != WithdrawalStatus.Refused) ComeBack(reason);
        return Result.Ok;
    }

    #region snippet:saga-deadline-cancel
    /// <summary>The deadline of miles. Nothing comes back yet: the partner may have credited them and lost the answer.</summary>
    public Result StartCancelling()
    {
        if (!CanBeCancelled(Reward)) return new WithdrawalCannotBeCancelled(Id, Reward);

        if (Status == WithdrawalStatus.AwaitingPartner) Status = WithdrawalStatus.Cancelling;
        return Result.Ok;
    }

    /// <summary>The partner confirmed the cancellation: it holds nothing under this key. Only now do the points come back.</summary>
    public Result ConfirmCancel()
    {
        if (Status == WithdrawalStatus.Cancelling) ComeBack(DeadlinePassed);
        return Result.Ok;
    }

    /// <summary>The partner rejected the cancellation — the member has spent the miles: it was a credit after all.</summary>
    public Result RejectCancel()
    {
        if (Status == WithdrawalStatus.Cancelling) Status = WithdrawalStatus.Credited;
        return Result.Ok;
    }
    #endregion

    private void ComeBack(string reason)
    {
        Status = WithdrawalStatus.Refused;
        RefusalReason = reason;
        AddDomainEvent(new WithdrawalRefusedDomainEvent(Id, AccountId, Points));   // its handler returns the points
    }
}
#endregion

public sealed record WithdrawalRequestedDomainEvent(
    WithdrawalId WithdrawalId, AccountId AccountId, Points Points, Reward Reward, DateTimeOffset RequestedAt) : DomainEvent;

public sealed record WithdrawalRefusedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, int Points) : DomainEvent;

public sealed record WithdrawalAlreadyRequestedDifferently(WithdrawalId WithdrawalId)
    : Error("bonus.withdrawal.already-requested-differently", "Another withdrawal has already been requested under this id.");

public sealed record WithdrawalAlreadyCredited(WithdrawalId WithdrawalId)
    : Error("bonus.withdrawal.already-credited", "The partner has already credited this withdrawal.");

public sealed record WithdrawalCannotBeCancelled(WithdrawalId WithdrawalId, Reward Reward)
    : Error("bonus.withdrawal.cannot-be-cancelled", "The partner cannot take this reward back, so the withdrawal waits for its answer.");
