using Koto.Domain;

namespace Shop.Application.Orders;

public sealed record OrderNotFound(Guid OrderId)
    : Error("shop.order.not-found", "There is no such order.");
