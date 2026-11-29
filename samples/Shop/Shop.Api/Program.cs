using FastEndpoints;
using Koto.Api.FastEndpoints;
using Koto.Application;
using Koto.Validation;
using Shop.Api.Infrastructure;
using Shop.Application.Customers;
using Shop.Application.Orders;

var builder = WebApplication.CreateBuilder(args);

#region snippet:wiring
builder.Services.AddKotoApi();
builder.Services.AddFastEndpoints();
builder.Services.AddKotoApplication(
    behaviors => behaviors.AddLoggingBehavior().AddValidationBehavior(),
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);
#endregion

builder.Services.AddSingleton<ICustomerRepository, InMemoryCustomers>();
builder.Services.AddSingleton<IOrderRepository, InMemoryOrders>();

var app = builder.Build();

app.UseKotoApi();
app.UseKotoFastEndpoints();

app.Run();
