using Koto.Domain;

namespace PureDomain.Accounts;

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record InsufficientFunds(int Available, int Requested)
    : Error("wallet.account.insufficient-funds", "Not enough coins on the account.");

public sealed record AccountOpened(AccountId AccountId) : DomainEvent;

public sealed record CoinsDeposited(int Amount) : DomainEvent;

public sealed record CoinsWithdrawn(int Amount) : DomainEvent;

/// <summary>An event-sourced aggregate: the base class comes from Koto.Domain, no storage package is needed.</summary>
public sealed class Account : EventSourcedAggregateRoot<AccountId>
{
    private Account() { }

    public int Balance { get; private set; }

    public static Account Open(AccountId id)
    {
        var account = new Account();
        account.RaiseEvent(new AccountOpened(id));
        return account;
    }

    public void Deposit(int amount) => RaiseEvent(new CoinsDeposited(amount));

    public Result Withdraw(int amount)
    {
        if (amount > Balance) return new InsufficientFunds(Balance, amount);

        RaiseEvent(new CoinsWithdrawn(amount));
        return Result.Ok;
    }

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case AccountOpened opened: Id = opened.AccountId; break;
            case CoinsDeposited deposited: Balance += deposited.Amount; break;
            case CoinsWithdrawn withdrawn: Balance -= withdrawn.Amount; break;
        }
    }
}
