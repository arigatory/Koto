using FastEndpoints;
using Koto.Api.FastEndpoints;
using Koto.Application;
using Koto.Validation;
using Shop.Api.Endpoints;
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

// The sample's own storage in memory (Infrastructure/InMemoryStorage.cs), only to run the sample: a command works on
// the stored aggregate itself. A real service calls AddKotoEFCore<ShopDbContext>() instead and registers its
// repositories the same way; a prototype without a database takes AddKotoInMemoryPersistence() from Koto.Testing,
// which behaves like a database (its own copy per unit of work, a rollback leaves nothing).
builder.Services.AddSingleton<ShopStore>();
builder.Services.AddScoped<ShopUnitOfWork>();
builder.Services.AddScoped<IUnitOfWork>(services => services.GetRequiredService<ShopUnitOfWork>());
builder.Services.AddScoped<ICustomerRepository, InMemoryCustomers>();
builder.Services.AddScoped<IOrderRepository, InMemoryOrders>();
builder.Services.AddScoped<ICustomerOrdersStore, InMemoryCustomerOrders>();
builder.Services.AddScoped<IIntegrationEventPublisher, ShopIntegrationEvents>();
builder.Services.AddSingleton<IPromoCodes, ShopPromoCodes>();
builder.Services.AddSingleton<PromoCodeGuesses>();

var app = builder.Build();

app.UseKotoApi();
app.UseKotoFastEndpoints();

app.Run();
