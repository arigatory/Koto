using AwesomeAssertions;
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
    private readonly InMemoryStore _store = new();
    private readonly Scenario _shop;

    public ShopScenarioTests()
    {
        var useCases = typeof(PlaceOrderHandler).Assembly;
        // The wiring of Shop.Api: validation before the transaction, storage in memory behind a real unit of work, which
        // is also the outbox: an integration event leaves with the commit into _store.Published.
        var services = new ServiceCollection()
            .AddKotoApplication(behaviors => behaviors.AddValidationBehavior().AddTransactionBehavior(), useCases)
            .AddKotoValidation(useCases)
            .AddSingleton(_store)
            .AddKotoInMemoryPersistence()
            .AddScoped<ICustomerRepository, InMemoryCustomers>()
            .AddScoped<IOrderRepository, InMemoryOrders>()
            .AddScoped<ICustomerOrdersStore, InMemoryCustomerOrders>()
            .AddSingleton<IPromoCodes>(new PromoCodes(new PromoCode("WELCOME10", DiscountPercent: 10)))
            .AddSingleton<TimeProvider>(_clock);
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
        _store.Published.Should().ContainSingle("a refused cancellation announces nothing");
    }

    [Fact]
    public async Task A_malformed_address_is_refused_before_anything_is_stored()
    {
        await _shop.Fails(new RegisterCustomerCommand("ann.example.com"), "shop.email.malformed");
        await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
    }

    [Fact]
    public async Task A_customer_has_a_limited_number_of_open_orders_and_a_cancellation_frees_one()
    {
        // The order and its customer change in one transaction: a domain event handler counts the order (ADR-040).
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        var orders = new List<Guid>();
        for (var i = 0; i < Customer.MaxOpenOrders; i++)
            orders.Add(await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)])));

        await _shop.Fails<CustomerHasTooManyOpenOrders>(new PlaceOrderCommand(ann, [new("Black tea", 1)]));

        await _shop.Succeeds(new CancelOrderCommand(orders[0], "Changed my mind"));
        _store.Published.Should().ContainSingle().Which.Should().BeOfType<OrderCancelledIntegrationEvent>()
            .Which.OrderId.Should().Be(orders[0]);
        await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Black tea", 1)]));
    }

    #region snippet:read-model-test
    [Fact]
    public async Task The_orders_of_a_customer_are_kept_ready_and_follow_every_command()
    {
        // The read model is refreshed in the transaction of each command, so the next query already sees it.
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        (await _shop.Succeeds(new GetCustomerOrdersQuery(ann))).Should().Be(
            new CustomerOrders(ann, Placed: 0, Open: 0, Cancelled: 0, LastPlacedAt: null));

        var first = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Black tea", 1)]));
        await _shop.Succeeds(new CancelOrderCommand(first, "Changed my mind"));

        (await _shop.Succeeds(new GetCustomerOrdersQuery(ann))).Should().Be(
            new CustomerOrders(ann, Placed: 2, Open: 1, Cancelled: 1, LastPlacedAt: Noon.AddMinutes(1)));
        await _shop.Fails<CustomerNotFound>(new GetCustomerOrdersQuery(Guid.NewGuid()));
    }
    #endregion

    [Fact]
    public async Task A_refused_order_leaves_the_read_model_as_it_was()
    {
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        for (var i = 0; i < Customer.MaxOpenOrders; i++)
            await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));

        await _shop.Fails<CustomerHasTooManyOpenOrders>(new PlaceOrderCommand(ann, [new("Black tea", 1)]));

        (await _shop.Succeeds(new GetCustomerOrdersQuery(ann))).Placed.Should().Be(Customer.MaxOpenOrders);
    }

    [Fact]
    public async Task Orders_are_found_page_by_page_and_by_status()
    {
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        var first = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));
        _clock.Advance(TimeSpan.FromMinutes(1));
        var second = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Black tea", 1)]));
        await _shop.Succeeds(new CancelOrderCommand(first, "Changed my mind"));

        var newest = await _shop.Succeeds(new FindOrdersQuery(null, Page: 1, PageSize: 1));
        var cancelled = await _shop.Succeeds(new FindOrdersQuery(OrderStatus.Cancelled, Page: 1, PageSize: 20));

        newest.Items.Select(order => order.Id).Should().Equal(second);
        newest.TotalCount.Should().Be(2);
        newest.HasNextPage.Should().BeTrue();
        cancelled.Items.Select(order => order.Id).Should().Equal(first);
        await _shop.Fails(new FindOrdersQuery(null, Page: 0, PageSize: 20), "validation.greater-than-or-equal.failed");
    }

    #region snippet:outcome-test
    [Fact]
    public async Task An_unknown_promo_code_is_counted_and_the_order_stops_taking_codes_after_three()
    {
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        var order = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));

        // An unknown code succeeds with an outcome: the count is saved, the endpoint answers 404.
        (await _shop.Succeeds(new ApplyPromoCodeCommand(order, "FREE"))).Should().Be(new PromoCodeUnknown(AttemptsLeft: 2));
        (await _shop.Succeeds(new ApplyPromoCodeCommand(order, "FREE100"))).Should().Be(new PromoCodeUnknown(AttemptsLeft: 1));
        (await _shop.Succeeds(new ApplyPromoCodeCommand(order, "GIFT"))).Should().Be(new PromoCodeUnknown(AttemptsLeft: 0));

        await _shop.Fails<PromoCodesLocked>(new ApplyPromoCodeCommand(order, "WELCOME10"));
    }
    #endregion

    [Fact]
    public async Task A_known_promo_code_gives_its_discount()
    {
        var ann = await _shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
        var order = await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 1)]));

        (await _shop.Succeeds(new ApplyPromoCodeCommand(order, "welcome10"))).Should().Be(new PromoCodeApplied(DiscountPercent: 10));
    }

    private sealed class PromoCodes(params PromoCode[] codes) : IPromoCodes
    {
        public Task<PromoCode?> FindAsync(string code, CancellationToken ct = default) =>
            Task.FromResult(codes.FirstOrDefault(known => string.Equals(known.Code, code, StringComparison.OrdinalIgnoreCase)));
    }

}

// The time a test sets: the handlers read it from TimeProvider, and a story moves it on.
#region snippet:test-clock
internal sealed class Clock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;
}
#endregion
