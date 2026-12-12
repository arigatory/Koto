using Koto.Api.FastEndpoints.Endpoints;
using Koto.Application;
using Shop.Application.Orders;

namespace Shop.Api.Endpoints;

// GET /orders?status=cancelled&page=1&pageSize=20 — the query string binds to the query; its validator checks the paging.
public sealed class FindOrdersEndpoint : QueryEndpoint<FindOrdersQuery, PagedList<OrderDto>>
{
    public override void Configure()
    {
        Get("/orders");
        AllowAnonymous();
    }
}
