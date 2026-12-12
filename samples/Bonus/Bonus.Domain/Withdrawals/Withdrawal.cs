using Bonus.Domain.Accounts;
using Koto.Domain;

namespace Bonus.Domain.Withdrawals;

public sealed record WithdrawalId(Guid Value) : StronglyTypedId<Guid>(Value);

public enum WithdrawalStatus
{
    AwaitingPartner,
    Credited,
    Refused,
}

/// <summary>Points that leave the account for the partner's loyalty programme. Its id comes from the client.</summary>
public sealed class Withdrawal : AggregateRoot<WithdrawalId>
{
    /// <summary>A withdrawal waits this long for the partner; then it is refused and the points come back.</summary>
    public static readonly TimeSpan PartnerDeadline = TimeSpan.FromMinutes(2);

    private Withdrawal(WithdrawalId id, AccountId accountId, int points, DateTimeOffset requestedAt) : base(id)
    {
        AccountId = accountId;
        Points = points;
        RequestedAt = requestedAt;
        Status = WithdrawalStatus.AwaitingPartner;
    }

    private Withdrawal() { }

    public AccountId AccountId { get; private set; } = null!;
    public int Points { get; private set; }
    public DateTimeOffset RequestedAt { get; private set; }
    public WithdrawalStatus Status { get; private set; }
    public string? RefusalReason { get; private set; }

    public bool IsCredited => Status == WithdrawalStatus.Credited;
    public bool IsRefused => Status == WithdrawalStatus.Refused;

    public static bool DeadlineHasPassed(DateTimeOffset requestedAt, DateTimeOffset now) => now - requestedAt > PartnerDeadline;

    public static Withdrawal Request(WithdrawalId id, AccountId accountId, Points points, DateTimeOffset now)
    {
        var withdrawal = new Withdrawal(id, accountId, points.Count, requestedAt: now);
        withdrawal.AddDomainEvent(new WithdrawalRequestedDomainEvent(id, accountId, points, now));
        return withdrawal;
    }

    /// <summary>The partner credited the points. A credit that comes after the refusal is recorded and cancelled.</summary>
    public Result ConfirmCredit()
    {
        if (IsCredited) return Result.Ok;
        if (IsRefused)
        {
            AddDomainEvent(new CreditCameAfterRefusalDomainEvent(Id));
            return Result.Ok;
        }

        Status = WithdrawalStatus.Credited;
        AddDomainEvent(new WithdrawalCreditedDomainEvent(Id));
        return Result.Ok;
    }

    /// <summary>The partner refused, or did not answer before the deadline: the points come back.</summary>
    public Result Refuse(string reason)
    {
        if (IsCredited) return new WithdrawalAlreadyCredited(Id);
        if (IsRefused) return Result.Ok;

        Status = WithdrawalStatus.Refused;
        RefusalReason = reason;
        AddDomainEvent(new WithdrawalRefusedDomainEvent(Id, AccountId, Points));
        return Result.Ok;
    }
}

public sealed record WithdrawalRequestedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, Points Points, DateTimeOffset RequestedAt)
    : DomainEvent;

[NoHandler]
public sealed record WithdrawalCreditedDomainEvent(WithdrawalId WithdrawalId) : DomainEvent;

public sealed record WithdrawalRefusedDomainEvent(WithdrawalId WithdrawalId, AccountId AccountId, int Points) : DomainEvent;

public sealed record CreditCameAfterRefusalDomainEvent(WithdrawalId WithdrawalId) : DomainEvent;

public sealed record WithdrawalAlreadyCredited(WithdrawalId WithdrawalId)
    : Error("bonus.withdrawal.already-credited", "The partner has already credited this withdrawal.");
