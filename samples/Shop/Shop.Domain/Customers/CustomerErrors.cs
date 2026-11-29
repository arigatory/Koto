using Koto.Domain;

namespace Shop.Domain.Customers;

// Everything that can go wrong with a customer. Each rule is a type; its properties reach the client as details.

public sealed record EmailIsRequired()
    : Error("shop.email.required", "An email address is required.");

public sealed record EmailIsTooLong(int MaxLength)
    : Error("shop.email.too-long", $"An email address can be at most {MaxLength} characters long.");

public sealed record EmailIsMalformed()
    : Error("shop.email.malformed", "This does not look like an email address.");
