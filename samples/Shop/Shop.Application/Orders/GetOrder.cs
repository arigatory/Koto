using Koto.Application;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

public sealed record GetOrderQuery(Guid OrderId) : IQuery<OrderDto>;

public sealed record OrderDto(
    Guid Id,
    Guid CustomerId,
    IReadOnlyList<OrderLineDto> Lines,
    DateTimeOffset PlacedAt,
    bool IsCancelled)
{
    public static OrderDto From(Order order) => new(
        order.Id.Value,
        order.CustomerId.Value,
        [.. order.Lines.Select(line => new OrderLineDto(line.Product, line.Quantity))],
        order.PlacedAt,
        order.IsCancelled);
}

public sealed record OrderLineDto(string Product, int Quantity);

public sealed class GetOrderHandler(IOrderRepository orders) : IQueryHandler<GetOrderQuery, OrderDto>
{
    public async Task<AppResult<OrderDto>> HandleAsync(GetOrderQuery query, CancellationToken ct = default)
    {
        var order = await orders.GetByIdAsync(new OrderId(query.OrderId), ct);
        if (order is null) return new OrderNotFound(query.OrderId);

        return OrderDto.From(order);
    }
}
