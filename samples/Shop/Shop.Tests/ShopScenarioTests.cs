using Koto.Application;
using Koto.Testing.Fakes;
using Koto.Testing.Scenarios;
using Koto.Validation;
using Microsoft.Extensions.DependencyInjection;
using Shop.Application.Customers;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Tests;

/// <summary>
/// The shop as a story: commands go one after another through the real pipeline (validation, handlers), and each
/// outcome is checked on the spot. A rule can be right on its own and still clash with another one; a story shows it.
/// </summary>
public class ShopScenarioTests
{
    private static readonly DateTimeOffset Noon = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly Clock _clock = new(Noon);
    private readonly Scenario _shop;

    public ShopScenarioTests()
    {
        var useCases = typeof(PlaceOrderHandler).Assembly;
        var services = new ServiceCollection()
            .AddSingleton<ICustomerRepository, FakeCustomers>()
            .AddSingleton<IOrderRepository, FakeOrders>()
            .AddSingleton<TimeProvider>(_clock)
            .AddKotoApplication(behaviors => behaviors.AddValidationBehavior(), useCases)
            .AddKotoValidation(useCases);
        _shop = new Scenario(services.BuildServiceProvider());
    }

    #region snippet:scenario
    [Fact]
    public async Task A_customer_registers_orders_and_changes_their_mind_in_time()
    {
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        await _shop.Fails<EmailAlreadyRegistered>(new RegisterCustomerCommand("Ann@Example.com"));

        var order = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 2)]));
        _clock.Advance(TimeSpan.FromMinutes(10));

        await _shop.Succeeds(new CancelOrderCommand(order, "Changed my mind"));
        await _shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again"));
    }
    #endregion

    [Fact]
    public async Task An_order_needs_a_registered_customer()
    {
        await _shop.Fails<CustomerNotFound>(new PlaceOrderCommand(Guid.NewGuid(), [new("Green tea", 1)]));
    }

    [Fact]
    public async Task A_cancelled_order_says_so_even_after_the_window_has_closed()
    {
        // Two rules could answer: "already cancelled" and "too late". The order checks the first one first.
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        var order = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));
        await _shop.Succeeds(new CancelOrderCommand(order, "Changed my mind"));
        _clock.Advance(Order.CancellationWindow + TimeSpan.FromMinutes(1));

        await _shop.Fails<OrderAlreadyCancelled>(new CancelOrderCommand(order, "Again, later"));
    }

    [Fact]
    public async Task A_malformed_address_is_stopped_before_the_handler()
    {
        await _shop.Fails(new RegisterCustomerCommand("ann.example.com"), "shop.email.malformed");
        await _shop.Fails(new RegisterCustomerCommand(null!), "general.value.is-required");
    }

    private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository;

    private sealed class FakeCustomers : FakeRepository<Customer, CustomerId>, ICustomerRepository
    {
        public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
            Task.FromResult(All.Any(customer => customer.Email == email));
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
