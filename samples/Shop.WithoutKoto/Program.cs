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
app.MapPost("/customers", async (RegisterCustomerRequest request, ShopService shop, CancellationToken ct) =>
    Reply.Ok(await shop.RegisterCustomerAsync(request, ct)));

app.MapPost("/orders", async (PlaceOrderRequest request, ShopService shop, CancellationToken ct) =>
    Reply.Ok(await shop.PlaceOrderAsync(request, ct)));

app.MapPost("/orders/{orderId:guid}/cancel", async (Guid orderId, CancelOrderRequest request, ShopService shop, CancellationToken ct) =>
{
    await shop.CancelOrderAsync(orderId, request, ct);
    return Reply.NoContent();
});

app.MapGet("/orders", async (string? status, int? page, int? pageSize, ShopService shop, CancellationToken ct) =>
    Reply.Ok(await shop.FindOrdersAsync(new FindOrdersRequest(status, page, pageSize), ct)));

app.MapGet("/orders/{orderId:guid}", async (Guid orderId, ShopService shop, CancellationToken ct) =>
    Reply.Ok(await shop.GetOrderAsync(orderId, ct)));
#endregion

app.Run();

namespace Shop.WithoutKoto
{
    /// <summary>Lets the behaviour tests point at this application.</summary>
    public sealed class EntryPoint;
}
