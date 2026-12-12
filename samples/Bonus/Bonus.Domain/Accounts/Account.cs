using Koto.Domain;

namespace Bonus.Domain.Accounts;

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static AccountId New() => new(Guid.NewGuid());
}

/// <summary>A member's bonus account: the points they hold.</summary>
public sealed class Account : AggregateRoot<AccountId>
{
    private Account(AccountId id, int balance) : base(id) => Balance = balance;

    private Account() { }

    /// <summary>How many points the account holds. Never below zero.</summary>
    public int Balance { get; private set; }

    /// <summary>A frozen account neither sends nor receives points.</summary>
    public bool IsFrozen { get; private set; }

    public static Account Open(AccountId id, Points welcomePoints) => new(id, welcomePoints.Count);

    public Result Send(Points points)
    {
        if (IsFrozen) return new FrozenAccountCannotSend(Id);
        if (Balance < points.Count) return new NotEnoughPoints(Id, Balance, points.Count);

        Balance -= points.Count;
        return Result.Ok;
    }

    public Result Receive(Points points)
    {
        if (IsFrozen) return new FrozenAccountCannotReceive(Id);

        Balance += points.Count;
        return Result.Ok;
    }

    /// <summary>Points of a withdrawal the partner never credited come back, to a frozen account too.</summary>
    public void TakeBack(Points points) => Balance += points.Count;

    /// <summary>Points the partner set aside for a top-up arrive, to an account frozen meanwhile too.</summary>
    public void Accept(Points points) => Balance += points.Count;

    public Result Freeze()
    {
        if (IsFrozen) return new AccountAlreadyFrozen(Id);

        IsFrozen = true;
        return Result.Ok;
    }

    public Result Unfreeze()
    {
        if (!IsFrozen) return new AccountNotFrozen(Id);

        IsFrozen = false;
        return Result.Ok;
    }
}
