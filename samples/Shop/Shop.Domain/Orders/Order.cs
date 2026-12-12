using Koto.Domain;
using Shop.Domain.Customers;

namespace Shop.Domain.Orders;

public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static OrderId New() => new(Guid.NewGuid());
}

/// <summary>What a customer asked the shop to deliver.</summary>
public sealed class Order : AggregateRoot<OrderId>
{
    /// <summary>An order holds at most this many lines.</summary>
    public const int MaxLines = 20;

    #region snippet:cancellation-window
    /// <summary>A customer may cancel an order this long after placing it.</summary>
    public static readonly TimeSpan CancellationWindow = TimeSpan.FromMinutes(30);
    #endregion

    private Order(OrderId id, CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset placedAt)
        : base(id)
    {
        CustomerId = customerId;
        Lines = lines;
        PlacedAt = placedAt;
    }

    public CustomerId CustomerId { get; }

    public IReadOnlyList<OrderLine> Lines { get; }

    public DateTimeOffset PlacedAt { get; }

    public bool IsCancelled { get; private set; }

    /// <summary>An order stops taking promo codes after this many unknown ones.</summary>
    public const int MaxUnknownPromoCodes = 3;

    public int UnknownPromoCodes { get; private set; }

    public int? DiscountPercent { get; private set; }

    #region snippet:rules
    public static Result<Order> Place(CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)
    {
        if (lines.Count == 0) return new OrderHasNoLines();
        if (lines.Count > MaxLines) return new OrderHasTooManyLines(MaxLines);

        var order = new Order(OrderId.New(), customerId, lines, placedAt: now);
        order.AddDomainEvent(new OrderPlacedDomainEvent(order.Id, customerId));
        return order;
    }

    #region snippet:cancel
    public Result Cancel(string reason, DateTimeOffset now)
    {
        if (IsCancelled) return new OrderAlreadyCancelled(Id);
        if (now > CancellableUntil) return new CancellationWindowClosed(CancellableUntil);

        IsCancelled = true;
        AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
        return Result.Ok;
    }

    private DateTimeOffset CancellableUntil => PlacedAt + CancellationWindow;
    #endregion
    #endregion

    #region snippet:outcome
    // An unknown code is no refusal of the order: the attempt is counted and must be saved, so it is an outcome.
    public Result<PromoCodeOutcome> ApplyPromoCode(PromoCode? promoCode)
    {
        if (IsCancelled) return new OrderAlreadyCancelled(Id);
        if (UnknownPromoCodes >= MaxUnknownPromoCodes) return new PromoCodesLocked(MaxUnknownPromoCodes);

        if (promoCode is null)
        {
            UnknownPromoCodes++;
            return new PromoCodeUnknown(AttemptsLeft: MaxUnknownPromoCodes - UnknownPromoCodes);
        }

        DiscountPercent = promoCode.DiscountPercent;
        return new PromoCodeApplied(promoCode.DiscountPercent);
    }
    #endregion
}
