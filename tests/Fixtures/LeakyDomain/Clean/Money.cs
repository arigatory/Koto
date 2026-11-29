using Koto.Domain;

namespace LeakyDomain.Clean;

public sealed record NegativeAmount() : Error("billing.money.negative-amount", "An amount cannot be negative.");

/// <summary>A pure corner of an otherwise leaky assembly.</summary>
public sealed record Money
{
    private Money(decimal amount) => Amount = amount;

    public decimal Amount { get; }

    public static Result<Money> Create(decimal amount)
    {
        if (amount < 0) return new NegativeAmount();

        return new Money(amount);
    }
}
