using Koto.Domain;

namespace Shop.Domain.Orders;

// Everything that can go wrong with an order. The list reads as the rules of the aggregate.

#region snippet:errors
public sealed record OrderHasNoLines()
    : Error("shop.order.no-lines", "An order needs at least one line.");

public sealed record OrderHasTooManyLines(int MaxLines)
    : Error("shop.order.too-many-lines", $"An order can hold at most {MaxLines} lines.");

#region snippet:cancel-errors
public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("shop.order.already-cancelled", "The order is already cancelled.");

public sealed record CancellationWindowClosed(DateTimeOffset ClosedAt)
    : Error("shop.order.cancellation-window-closed", "It is too late to cancel this order.");
#endregion
#endregion

public sealed record ProductIsRequired()
    : Error("shop.order-line.product-required", "A line needs a product.");

public sealed record QuantityMustBePositive(int Quantity)
    : Error("shop.order-line.quantity-not-positive", "The quantity must be at least one.");
