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
    private readonly FakeIntegrationEventPublisher _published = new();
    private readonly Scenario _shop;

    public ShopScenarioTests()
    {
        var useCases = typeof(PlaceOrderHandler).Assembly;
        // The wiring of Shop.Api: validation before the transaction, storage in memory behind a real unit of work.
        var services = new ServiceCollection()
            .AddKotoApplication(behaviors => behaviors.AddValidationBehavior().AddTransactionBehavior(), useCases)
            .AddKotoValidation(useCases)
            .AddKotoInMemoryPersistence()
            .AddScoped<ICustomerRepository, Customers>()
            .AddScoped<IOrderRepository, Orders>()
            .AddSingleton<IIntegrationEventPublisher>(_published)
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
        _published.GetPublishedEvent<OrderCancelledIntegrationEvent>().OrderId.Should().Be(orders[0]);
        await _shop.Succeeds(new PlaceOrderCommand(ann, [new("Black tea", 1)]));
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

    private sealed class Orders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository
    {
        public Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default)
        {
            var found = Where(order => cancelled is null || order.IsCancelled == cancelled).OrderByDescending(order => order.PlacedAt).ToList();
            return Task.FromResult(new PagedList<Order>([.. found.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, found.Count));
        }
    }

    private sealed class Customers(InMemoryUnitOfWork unitOfWork)
        : InMemoryRepository<Customer, CustomerId>(unitOfWork), ICustomerRepository
    {
        public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
            Task.FromResult(Where(customer => customer.Email == email).Any());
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
