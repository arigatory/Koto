using Koto.Domain;

namespace Points.Domain;

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record PointsSent(AccountId From, AccountId To, int Points) : DomainEvent;

public sealed record PointsReceived(AccountId Account, int Points) : DomainEvent;

public sealed record ReceiptRecorded(AccountId Account) : DomainEvent;

public sealed record NotEnoughPoints(int Balance) : Error("points.account.not-enough-points", "The account holds fewer points.");

public sealed record AccountIsFrozen(Guid AccountId) : Error("points.account.frozen", "A frozen account receives nothing.");

public sealed record DailyLimitReached(int PerDay) : Error("points.account.daily-limit-reached", "No more transfers today.");

public sealed record AccountNotFound(Guid AccountId) : Error("points.account.not-found", "There is no such account.");

/// <summary>Points a member holds.</summary>
public sealed class Account : AggregateRoot<AccountId>
{
    private Account(AccountId id) : base(id) { }

    public int Balance { get; private set; }

    public bool Frozen { get; private set; }

    /// <summary>Points leave one account for another.</summary>
    public Result Send(AccountId to, int points, TransferLimit limit)
    {
        if (limit.IsReached) return new DailyLimitReached(limit.PerDay);
        if (points > Balance) return new NotEnoughPoints(Balance);
        Balance -= points;
        AddDomainEvent(new PointsSent(Id, to, points));
        return Result.Ok;
    }

    /// <summary>Points arrive.</summary>
    public Result Receive(int points)
    {
        if (Frozen) return new AccountIsFrozen(Id.Value);
        Balance += points;
        AddDomainEvent(new PointsReceived(Id, points));
        return Result.Ok;
    }
}

/// <summary>Every receipt, for the statement.</summary>
public sealed class Ledger : AggregateRoot<AccountId>
{
    private Ledger(AccountId id) : base(id) { }

    private readonly List<Receipt> _receipts = [];

    public IReadOnlyList<Receipt> Receipts => _receipts;

    public void Record(int points)
    {
        _receipts.Add(new Receipt(Guid.NewGuid(), points));
        AddDomainEvent(new ReceiptRecorded(Id));
    }
}

/// <summary>One line of the statement.</summary>
public sealed class Receipt : Entity<Guid>
{
    /// <summary>From this many points a receipt is large.</summary>
    public const int LargeFrom = 100;

    internal Receipt(Guid id, int points) : base(id) => Points = points;

    public int Points { get; }

    /// <summary>A receipt of nothing, kept for the record.</summary>
    public bool IsEmpty => Points == 0;

    /// <summary>A receipt the statement shows in bold.</summary>
    public bool IsLarge(int threshold) => Points >= threshold;
}

/// <summary>What the bank knows about the sender today: a fact from outside the account.</summary>
public sealed record TransferLimit(int PerDay, int SentToday)
{
    /// <summary>How many transfers a day allows when the bank says nothing else.</summary>
    public const int UsualPerDay = 10;

    /// <summary>The sender has sent as many transfers today as a day allows.</summary>
    public bool IsReached => SentToday >= PerDay;
}

/// <summary>Points as an amount.</summary>
public sealed record Bonus
{
    private Bonus(int points) => Points = points;

    public int Points { get; }

    /// <summary>No points at all.</summary>
    public bool IsNone => Points == 0;

    public static Bonus Of(int points) => new(points);
}

/// <summary>The refusals of an account, built in one place.</summary>
public static class AccountErrors
{
    public static AccountIsFrozen Frozen(Guid accountId) => new(accountId);
}
