using Bonus.Domain.Accounts;
using Koto.Domain;

namespace Bonus.Domain.Transfers;

public sealed record TransferId(Guid Value) : StronglyTypedId<Guid>(Value);

/// <summary>Points moved from one account to another. Its id comes from the client, so a repeat is recognised.</summary>
public sealed class Transfer : AggregateRoot<TransferId>
{
    private Transfer(TransferId id, AccountId from, AccountId to, int points, DateTimeOffset madeAt) : base(id)
    {
        From = from;
        To = to;
        Points = points;
        MadeAt = madeAt;
    }

    private Transfer() { }

    public AccountId From { get; private set; } = null!;
    public AccountId To { get; private set; } = null!;
    public int Points { get; private set; }
    public DateTimeOffset MadeAt { get; private set; }

    #region snippet:transfer
    public static Result<Transfer> Make(TransferId id, AccountId from, AccountId to, Points points, DateTimeOffset now)
    {
        if (from == to) return new TransferToTheSameAccount(from);

        var transfer = new Transfer(id, from, to, points.Count, madeAt: now);
        transfer.AddDomainEvent(new TransferMadeDomainEvent(id, from, to, points, now));
        return transfer;
    }

    /// <summary>The same request again is fine: it was already done. The same id for another request is refused.</summary>
    public Result AcceptRepeat(AccountId from, AccountId to, int points)
    {
        if (From != from || To != to || Points != points) return new TransferAlreadyMadeDifferently(Id);

        return Result.Ok;
    }
    #endregion
}

public sealed record TransferMadeDomainEvent(TransferId TransferId, AccountId From, AccountId To, Points Points, DateTimeOffset MadeAt)
    : DomainEvent;

public sealed record TransferAlreadyMadeDifferently(TransferId TransferId)
    : Error("bonus.transfer.already-made-differently", "Another transfer has already been made under this id.");

public sealed record TransferToTheSameAccount(AccountId AccountId)
    : Error("bonus.transfer.same-account", "Points cannot move to the account they come from.");
