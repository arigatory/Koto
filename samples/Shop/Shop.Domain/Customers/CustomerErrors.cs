using Koto.Domain;

namespace Shop.Domain.Customers;

// Everything that can go wrong with a customer. Each rule is a type; its properties reach the client as details.

public sealed record EmailIsMalformed()
    : Error("shop.email.malformed", "This does not look like an email address.");

public sealed record StaffCannotRegisterAsCustomers()
    : Error("shop.customer.staff-address", "A staff address cannot be used to register as a customer.");

public sealed record CustomerHasTooManyOpenOrders(int MaxOpenOrders)
    : Error("shop.customer.too-many-open-orders", "This customer already has as many open orders as allowed.");
