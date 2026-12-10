using Shop.WithoutKoto.Api;
using Shop.WithoutKoto.Application;
using Shop.WithoutKoto.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Customers>();
builder.Services.AddSingleton<Orders>();
builder.Services.AddScoped<ShopService>();

var app = builder.Build();

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ErrorHandlingMiddleware>();

#region snippet:endpoint
app.MapPost("/customers", async (RegisterCustomerRequest request, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.RegisterCustomerAsync(request, ct)));

app.MapPost("/orders", async (PlaceOrderRequest request, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.PlaceOrderAsync(request, ct)));

app.MapPost("/orders/{orderId:guid}/cancel", async (Guid orderId, CancelOrderRequest request, ShopService shop, HttpContext http, CancellationToken ct) =>
{
    await shop.CancelOrderAsync(orderId, request, ct);
    return Reply.Ok(http);
});

app.MapGet("/orders", async (string? status, int? page, int? pageSize, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.FindOrdersAsync(new FindOrdersRequest(status, page ?? 0, pageSize ?? 0), ct)));

app.MapGet("/orders/{orderId:guid}", async (Guid orderId, ShopService shop, HttpContext http, CancellationToken ct) =>
    Reply.Ok(http, await shop.GetOrderAsync(orderId, ct)));
#endregion

app.Run();

namespace Shop.WithoutKoto
{
    /// <summary>Lets the behaviour tests point at this application.</summary>
    public sealed class EntryPoint;
}
