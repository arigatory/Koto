using Koto.Api.FastEndpoints.Endpoints;
using Shop.Application.Customers;
using Shop.Application.Orders;

namespace Shop.Api.Endpoints;

// An endpoint names the route. Binding, dispatching, the answer (the result itself, 204 without a value, the envelope of a
// refusal) and the HTTP status are Koto's job.

public sealed class RegisterCustomerEndpoint : CommandEndpoint<RegisterCustomerCommand, Guid>
{
    public override void Configure()
    {
        Post("/customers");
        AllowAnonymous();
    }
}

public sealed class PlaceOrderEndpoint : CommandEndpoint<PlaceOrderCommand, Guid>
{
    public override void Configure()
    {
        Post("/orders");
        AllowAnonymous();
    }
}

#region snippet:endpoint
public sealed class CancelOrderEndpoint : CommandEndpoint<CancelOrderCommand>
{
    public override void Configure()
    {
        Post("/orders/{orderId}/cancel");
        AllowAnonymous();
    }
}
#endregion

public sealed class GetOrderEndpoint : QueryEndpoint<GetOrderQuery, OrderDto>
{
    public override void Configure()
    {
        Get("/orders/{orderId}");
        AllowAnonymous();
    }
}
