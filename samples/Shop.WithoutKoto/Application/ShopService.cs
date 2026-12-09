using Shop.WithoutKoto.Domain;
using Shop.WithoutKoto.Infrastructure;

namespace Shop.WithoutKoto.Application;

public sealed record RegisterCustomerRequest(string? Email);

public sealed record PlaceOrderRequest(Guid CustomerId, IReadOnlyList<PlaceOrderLine>? Lines);

public sealed record PlaceOrderLine(string Product, int Quantity);

public sealed record CancelOrderRequest(string? Reason);

public sealed record OrderDto(Guid Id, Guid CustomerId, IReadOnlyList<OrderLineDto> Lines, DateTimeOffset PlacedAt, bool IsCancelled);

public sealed record OrderLineDto(string Product, int Quantity);

/// <summary>The use cases. Each one also has to say which request field a broken rule belongs to.</summary>
public sealed class ShopService(Customers customers, Orders orders, TimeProvider clock)
{
    public async Task<Guid> RegisterCustomerAsync(RegisterCustomerRequest request, CancellationToken ct)
    {
        if (request.Email is null) throw new ValueIsRequiredException { Field = "email" };

        Email email;
        try
        {
            email = new Email(request.Email);
        }
        catch (ShopException broken)
        {
            broken.Field = "email";
            throw;
        }

        if (await customers.IsRegisteredAsync(email, ct))
            throw new EmailAlreadyRegisteredException(email.Address) { Field = "email" };

        Customer customer;
        try
        {
            customer = new Customer(email);
        }
        catch (ShopException broken)
        {
            broken.Field = "email";
            throw;
        }

        customers.Add(customer);
        return customer.Id;
    }

    public async Task<Guid> PlaceOrderAsync(PlaceOrderRequest request, CancellationToken ct)
    {
        if (request.Lines is null) throw new ValueIsRequiredException { Field = "lines" };

        var customer = await customers.FindAsync(request.CustomerId, ct)
            ?? throw new CustomerNotFoundException(request.CustomerId);

        #region snippet:all-errors
        // An exception stops at the first broken rule. To report every bad line, catch them one by one.
        var lines = new List<OrderLine>();
        var broken = new List<ShopException>();
        foreach (var line in request.Lines)
        {
            try
            {
                lines.Add(new OrderLine(line.Product, line.Quantity));
            }
            catch (ShopException rule)
            {
                rule.Field = "lines";
                broken.Add(rule);
            }
        }

        if (broken.Count > 0)
            throw new SeveralRulesBrokenException(broken);
        #endregion

        var order = new Order(customer.Id, lines, clock.GetUtcNow());
        orders.Add(order);
        return order.Id;
    }

    #region snippet:handler
    public async Task CancelOrderAsync(Guid orderId, CancelOrderRequest request, CancellationToken ct)
    {
        if (request.Reason is null) throw new ValueIsRequiredException { Field = "reason" };
        var order = await orders.FindAsync(orderId, ct)
            ?? throw new OrderNotFoundException(orderId);

        order.Cancel(request.Reason, clock.GetUtcNow());
    }
    #endregion

    public async Task<OrderDto> GetOrderAsync(Guid orderId, CancellationToken ct)
    {
        var order = await orders.FindAsync(orderId, ct)
            ?? throw new OrderNotFoundException(orderId);

        return new OrderDto(
            order.Id,
            order.CustomerId,
            [.. order.Lines.Select(line => new OrderLineDto(line.Product, line.Quantity))],
            order.PlacedAt,
            order.IsCancelled);
    }
}
