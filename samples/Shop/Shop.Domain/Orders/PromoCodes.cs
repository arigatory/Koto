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
