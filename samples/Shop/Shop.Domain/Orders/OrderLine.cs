using Koto.Domain;

namespace Shop.Domain.Orders;

/// <summary>One product and how many of it.</summary>
public sealed record OrderLine
{
    private OrderLine(string product, int quantity)
    {
        Product = product;
        Quantity = quantity;
    }

    public string Product { get; }

    public int Quantity { get; }

    public static Result<OrderLine> Create(string product, int quantity)
    {
        if (string.IsNullOrWhiteSpace(product)) return new OrderLineHasNoProduct();
        if (quantity <= 0) return new QuantityMustBePositive(quantity);

        return new OrderLine(product.Trim(), quantity);
    }
}
