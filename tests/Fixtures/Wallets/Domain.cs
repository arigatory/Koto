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

    public int Amount { get; private init; }

    public static Result<Coins> Create(int amount) => amount < 0 ? new CoinsCannotBeNegative(amount) : new Coins(amount);
}

public sealed record NotEnoughCoins(WalletId Wallet, int Balance, int Wanted)
    : Error("wallets.wallet.not-enough-coins", "The wallet does not have that many coins.");

public sealed record WalletFrozen(WalletId Wallet) : Error("wallets.wallet.frozen", "The wallet is frozen.");

/// <summary>Coins left the sender; the recipient gets them in a handler of this event.</summary>
public sealed record CoinsSent(TransferId TransferId, WalletId From, WalletId To, Coins Coins, DateTimeOffset SentAt) : DomainEvent;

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

    public Result Receive(Coins coins)
    {
        if (IsFrozen)
            return new WalletFrozen(Id);

        Balance += coins.Amount;
        return Result.Ok;
    }

    /// <summary>The coins of a transfer the recipient refused come back, frozen or not.</summary>
    public void TakeBack(Coins coins) => Balance += coins.Amount;

    public void Freeze() => IsFrozen = true;
}
