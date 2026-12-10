using Koto.Domain;

namespace Wallets;

public sealed record WalletId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static WalletId New() => new(Guid.NewGuid());
}

public sealed record TransferId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static TransferId New() => new(Guid.NewGuid());
}

public sealed record CoinsCannotBeNegative(int Amount) : Error("wallets.coins.negative", "Coins cannot be negative.");

/// <summary>The value object recipe: a private constructor, a factory that parses. It travels inside CoinsSent.</summary>
public sealed record Coins
{
    private Coins(int amount) => Amount = amount;

    public int Amount { get; }

    public static Result<Coins> Create(int amount) => amount < 0 ? new CoinsCannotBeNegative(amount) : new Coins(amount);
}

public sealed record NotEnoughCoins(WalletId Wallet, int Balance, int Wanted)
    : Error("wallets.wallet.not-enough-coins", "The wallet does not have that many coins.");

public sealed record WalletFrozen(WalletId Wallet) : Error("wallets.wallet.frozen", "The wallet is frozen.");

/// <summary>Coins left the sender; the recipient gets them in a handler of this event, in the same transaction.</summary>
public sealed record CoinsSent(TransferId TransferId, WalletId From, WalletId To, Coins Coins, DateTimeOffset SentAt) : DomainEvent;

/// <summary>Coins arrived. Raised by the recipient, so a chain of handlers continues from it.</summary>
public sealed record CoinsReceived(TransferId TransferId, WalletId To, Coins Coins) : DomainEvent;

[NoHandler]
public sealed record WalletFrozenDomainEvent(WalletId Wallet) : DomainEvent;

public sealed class Wallet : AggregateRoot<WalletId>
{
    private Wallet()
    {
    }

    public int Balance { get; private set; }

    public bool IsFrozen { get; private set; }

    public static Wallet Open(WalletId id, int balance) => new() { Id = id, Balance = balance };

    public Result Send(TransferId transfer, WalletId to, Coins coins, DateTimeOffset now)
    {
        if (IsFrozen)
            return new WalletFrozen(Id);
        if (Balance < coins.Amount)
            return new NotEnoughCoins(Id, Balance, coins.Amount);

        Balance -= coins.Amount;
        AddDomainEvent(new CoinsSent(transfer, Id, to, coins, now));
        return Result.Ok;
    }

    public Result Receive(TransferId transfer, Coins coins)
    {
        if (IsFrozen)
            return new WalletFrozen(Id);

        Balance += coins.Amount;
        AddDomainEvent(new CoinsReceived(transfer, Id, coins));
        return Result.Ok;
    }

    public void Freeze()
    {
        IsFrozen = true;
        AddDomainEvent(new WalletFrozenDomainEvent(Id));
    }
}
