using Koto.Domain;

namespace QueuedEvents;

public sealed record WalletId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record CoinsNegative(int Amount) : Error("wallets.coins.negative", "Coins cannot be negative.");

/// <summary>The value object recipe: a private constructor, a factory that parses.</summary>
public sealed record Coins
{
    private Coins(int amount) => Amount = amount;

    public int Amount { get; }

    public bool IsZero => Amount == 0;

    public static Result<Coins> Create(int amount) => amount < 0 ? new CoinsNegative(amount) : new Coins(amount);
}

public enum Channel
{
    Web,
    Mobile,
}

public sealed record CoinsSent(
    WalletId From, WalletId To, Coins Coins, Channel Channel, IReadOnlyList<string> Tags, string? Note, DateTimeOffset SentAt)
    : DomainEvent;

/// <summary>Nobody reacts to it: it never goes through the queue, so it is not checked.</summary>
[NotPublished]
public sealed record WalletOpened(WalletId Wallet, Rate Rate) : DomainEvent;

/// <summary>A value kept in a field the serializer does not see: it comes back as zero.</summary>
public sealed class Rate
{
    private readonly decimal _percent;

    private Rate(decimal percent) => _percent = percent;

    public decimal Percent => _percent;

    public static Rate Of(decimal percent) => new(percent);
}

public sealed record RateChanged(WalletId Wallet, Rate Rate) : DomainEvent;
