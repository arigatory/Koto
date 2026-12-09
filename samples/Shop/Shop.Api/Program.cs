using FastEndpoints;
using Koto.Api.FastEndpoints;
using Koto.Application;
using Koto.Testing.Fakes;
using Koto.Validation;
using Shop.Api.Infrastructure;
using Shop.Application.Customers;
using Shop.Application.Orders;

var builder = WebApplication.CreateBuilder(args);

#region snippet:wiring
builder.Services.AddKotoApi();
builder.Services.AddFastEndpoints();
builder.Services.AddKotoApplication(
    behaviors => behaviors.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);
#endregion

// Storage in memory with a real unit of work: a command commits or rolls back. A real service calls
// AddKotoEFCore<ShopDbContext>() instead, and registers its repositories the same way.
builder.Services.AddKotoInMemoryPersistence();
builder.Services.AddScoped<ICustomerRepository, InMemoryCustomers>();
builder.Services.AddScoped<IOrderRepository, InMemoryOrders>();

var app = builder.Build();

app.UseKotoApi();
app.UseKotoFastEndpoints();

app.Run();
