using System.Linq.Expressions;
using Bonus.Domain.Accounts;
using Koto.Domain;

namespace Bonus.Domain.TopUps;

public sealed record TopUpId(Guid Value) : StronglyTypedId<Guid>(Value);

public enum TopUpStatus
{
    /// <summary>The partner is asked to set the member's points aside; it has not answered yet.</summary>
    AwaitingHold,

    Credited,
    Refused,
}

/// <summary>
/// Points that come to the account from the member's balance at the partner. The partner only sets them aside (a hold):
/// the member gets them here once the hold is confirmed, and not before. Its id comes from the client and is the key of
/// every call to the partner.
/// </summary>
public sealed class TopUp : AggregateRoot<TopUpId>
{
    /// <summary>A top-up waits this long for the partner's answer.</summary>
    public static readonly TimeSpan PartnerDeadline = TimeSpan.FromMinutes(2);

    /// <summary>The reason of a top-up the partner did not answer in time.</summary>
    public const string DeadlinePassed = "bonus.top-up.deadline-passed";

    private TopUp(TopUpId id, AccountId accountId, int points, DateTimeOffset requestedAt) : base(id)
    {
        AccountId = accountId;
        Points = points;
        RequestedAt = requestedAt;
        Status = TopUpStatus.AwaitingHold;
    }

    private TopUp() { }

    public AccountId AccountId { get; private set; } = null!;
    public int Points { get; private set; }
    public DateTimeOffset RequestedAt { get; private set; }
    public TopUpStatus Status { get; private set; }
    public string? RefusalReason { get; private set; }

    /// <summary>A refused top-up may still have a hold at the partner: it is released until the partner confirms.</summary>
    public bool ReleasePending { get; private set; }

    /// <summary>What still waits for the partner. The job reads exactly these, so a state left out here would wait for ever.</summary>
    public static readonly Expression<Func<TopUp, bool>> WaitsForThePartner =
        topUp => topUp.Status == TopUpStatus.AwaitingHold || topUp.ReleasePending;

    public static bool DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now) => now - requestedAt > PartnerDeadline;

    public static Result<TopUp> Request(TopUpId id, Account account, Points points, DateTimeOffset now)
    {
        if (account.IsFrozen) return new FrozenAccountCannotReceive(account.Id);

        var topUp = new TopUp(id, account.Id, points.Count, requestedAt: now);
        topUp.AddDomainEvent(new TopUpRequestedDomainEvent(id, account.Id, points, now));
        return topUp;
    }

    /// <summary>The same request again is fine: it was already taken. The same id for another request is refused.</summary>
    public Result AcceptRepeat(AccountId accountId, int points)
    {
        if (AccountId != accountId || Points != points) return new TopUpAlreadyRequestedDifferently(Id);

        return Result.Ok;
    }

    #region snippet:saga-deadline-hold
    /// <summary>The partner holds the points: they arrive here. A hold that comes after the refusal is released.</summary>
    public Result ConfirmHold()
    {
        if (Status == TopUpStatus.AwaitingHold)
        {
            Status = TopUpStatus.Credited;
            AddDomainEvent(new TopUpCreditedDomainEvent(Id, AccountId, Points));   // its handler credits the account
        }
        else if (Status == TopUpStatus.Refused)
        {
            ReleasePending = true;
        }

        return Result.Ok;
    }

    /// <summary>
    /// The deadline refuses at once: a hold gave the member nothing, so a hold released late is points that waited,
    /// never points twice. The partner may hold them all the same (the answer was lost): the release is pending.
    /// </summary>
    public Result Expire()
    {
        if (Status != TopUpStatus.AwaitingHold) return Result.Ok;

        Status = TopUpStatus.Refused;
        RefusalReason = DeadlinePassed;
        ReleasePending = true;
        return Result.Ok;
    }

    /// <summary>The partner confirmed the release: it holds nothing under this key.</summary>
    public Result ConfirmRelease()
    {
        ReleasePending = false;
        return Result.Ok;
    }
    #endregion

    /// <summary>The partner refused with a code of its own: it holds nothing under this key and never will.</summary>
    public Result Refuse(string reason)
    {
        if (Status != TopUpStatus.AwaitingHold) return Result.Ok;

        Status = TopUpStatus.Refused;
        RefusalReason = reason;
        return Result.Ok;
    }
}

public sealed record TopUpRequestedDomainEvent(TopUpId TopUpId, AccountId AccountId, Points Points, DateTimeOffset RequestedAt) : DomainEvent;

public sealed record TopUpCreditedDomainEvent(TopUpId TopUpId, AccountId AccountId, int Points) : DomainEvent;

public sealed record TopUpAlreadyRequestedDifferently(TopUpId TopUpId)
    : Error("bonus.top-up.already-requested-differently", "Another top-up has already been requested under this id.");
