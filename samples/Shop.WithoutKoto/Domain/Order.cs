namespace Shop.WithoutKoto.Domain;

/// <summary>One product and how many of it.</summary>
public sealed record OrderLine
{
    public OrderLine(string product, int quantity)
    {
        if (string.IsNullOrWhiteSpace(product)) throw new OrderLineHasNoProductException();
        if (quantity <= 0) throw new QuantityMustBePositiveException(quantity);

        Product = product.Trim();
        Quantity = quantity;
    }

    public string Product { get; }

    public int Quantity { get; }
}

#region snippet:aggregate
/// <summary>What a customer asked the shop to deliver.</summary>
public sealed class Order
{
    /// <summary>An order holds at most this many lines.</summary>
    public const int MaxLines = 20;

    /// <summary>A customer may cancel an order this long after placing it.</summary>
    public static readonly TimeSpan CancellationWindow = TimeSpan.FromMinutes(30);

    // Domain events are collected by hand; something else has to remember to publish and clear them.
    private readonly List<object> _events = [];

    public Order(Guid customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)
    {
        if (lines.Count == 0) throw new OrderHasNoLinesException();
        if (lines.Count > MaxLines) throw new OrderHasTooManyLinesException(MaxLines);

        Id = Guid.NewGuid();
        CustomerId = customerId;
        Lines = lines;
        PlacedAt = now;
        _events.Add(new OrderPlaced(Id, customerId));
    }

    public Guid Id { get; }

    public Guid CustomerId { get; }

    public IReadOnlyList<OrderLine> Lines { get; }

    public DateTimeOffset PlacedAt { get; }

    public bool IsCancelled { get; private set; }

    public IReadOnlyList<object> Events => _events;

    #region snippet:cancel
    public void Cancel(string reason, DateTimeOffset now)
    {
        if (IsCancelled) throw new OrderAlreadyCancelledException(Id);
        if (now > CancellableUntil) throw new CancellationWindowClosedException(CancellableUntil);

        IsCancelled = true;
        _events.Add(new OrderCancelled(Id, reason));
    }

    private DateTimeOffset CancellableUntil => PlacedAt + CancellationWindow;
    #endregion
}
#endregion

public sealed record OrderPlaced(Guid OrderId, Guid CustomerId);

public sealed record OrderCancelled(Guid OrderId, string Reason);
