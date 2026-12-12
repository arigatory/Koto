using Koto.Domain;

namespace Shop.Domain.Orders;

/// <summary>A code the shop gives out, and the discount it brings.</summary>
public sealed record PromoCode(string Code, int DiscountPercent);

#region snippet:outcomes
/// <summary>How applying a promo code to an order ends. Each ending is saved.</summary>
public abstract record PromoCodeOutcome : Outcome;

public sealed record PromoCodeApplied(int DiscountPercent) : PromoCodeOutcome;

public sealed record PromoCodeUnknown(int AttemptsLeft) : PromoCodeOutcome;
#endregion

public sealed record PromoCodesLocked(int MaxUnknownPromoCodes)
    : Error("shop.order.promo-codes-locked", "The order takes no more promo codes.");

// What the client hears about promo codes at the HTTP boundary: an unknown code (the answer to the outcome
// PromoCodeUnknown) and the limit by the client's address. Refusals live in the domain with the other errors; their
// tests are HTTP tests that end in response.Should().BeRefusalWith<T>().

public sealed record PromoCodeNotFound(int AttemptsLeft)
    : Error("shop.promo-code.not-found", "There is no such promo code.");

public sealed record TooManyPromoCodeGuesses()
    : Error("shop.promo-code.rate-limited", "Too many promo codes from one client. Try again in a minute.");
