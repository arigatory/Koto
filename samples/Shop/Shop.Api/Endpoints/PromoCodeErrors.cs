using Koto.Domain;

namespace Shop.Api.Endpoints;

// What the HTTP boundary answers about promo codes: an unknown code (the answer to the outcome PromoCodeUnknown) and
// the limit by the client's address. Their tests are HTTP tests (Shop.Behaviour.Tests).

public sealed record PromoCodeNotFound(int AttemptsLeft)
    : Error("shop.promo-code.not-found", "There is no such promo code.");

public sealed record TooManyPromoCodeGuesses()
    : Error("shop.promo-code.rate-limited", "Too many promo codes from one client. Try again in a minute.");
