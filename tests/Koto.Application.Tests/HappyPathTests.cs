using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests;

/// <summary>
/// The shape README and ADR-027 promise, compiled and run: an aggregate operation without <c>Unit</c>
/// and a handler that returns domain outcomes as they are — no <c>Enrich()</c>, no <c>Unit.Value</c>.
/// </summary>
public class HappyPathTests
{
    // ── Domain ─────────────────────────────────────────────────────────────────

    private sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)
    {
        public static OrderId New() => new(Guid.NewGuid());
    }

    private sealed record OrderHasNoItems()
        : Error("orders.order.no-items", "An order needs at least one item.");

    private sealed record OrderAlreadyCancelled(OrderId OrderId)
        : Error("orders.order.already-cancelled", "The order is already cancelled.");

    private sealed record OrderNotFound(OrderId OrderId)
        : Error("orders.order.not-found", "The order was not found.");

    [NoHandler]
    private sealed record OrderCancelledDomainEvent(OrderId OrderId, string Reason) : DomainEvent;

    private sealed class Order : AggregateRoot<OrderId>
    {
        private Order(OrderId id) : base(id) { }

        public bool IsCancelled { get; private set; }

        public static Result<Order> Place(IReadOnlyList<string> items)
        {
            if (items.Count == 0) return new OrderHasNoItems();

            return new Order(OrderId.New());
        }

        public Result Cancel(string reason)
        {
            if (IsCancelled) return new OrderAlreadyCancelled(Id);

            IsCancelled = true;
            AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
            return Result.Ok;
        }
    }

    private sealed class Orders
    {
        private readonly Dictionary<OrderId, Order> _store = [];

        public void Add(Order order) => _store[order.Id] = order;

        public Task<Order?> GetByIdAsync(OrderId id, CancellationToken ct) =>
            Task.FromResult(_store.GetValueOrDefault(id));
    }

    // ── Application ────────────────────────────────────────────────────────────

    private sealed record PlaceOrderCommand(IReadOnlyList<string> Items) : ICommand<OrderId>;

    private sealed class PlaceOrderHandler(Orders orders) : ICommandHandler<PlaceOrderCommand, OrderId>
    {
        public Task<AppResult<OrderId>> HandleAsync(PlaceOrderCommand command, CancellationToken ct = default)
        {
            var order = Order.Place(command.Items);
            if (order.IsFailure) return Task.FromResult<AppResult<OrderId>>(order.Errors);

            orders.Add(order.Value);
            return Task.FromResult<AppResult<OrderId>>(order.Value.Id);
        }
    }

    private sealed record CancelOrderCommand(OrderId OrderId, string Reason) : ICommand;

    private sealed class CancelOrderHandler(Orders orders) : ICommandHandler<CancelOrderCommand>
    {
        public async Task<AppResult> HandleAsync(CancelOrderCommand command, CancellationToken ct = default)
        {
            var order = await orders.GetByIdAsync(command.OrderId, ct);
            if (order is null) return new OrderNotFound(command.OrderId);

            return order.Cancel(command.Reason);
        }
    }

    // ── Scenarios ──────────────────────────────────────────────────────────────

    private static (ICqrsDispatcher Dispatcher, Orders Orders) Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Orders>();
        services.AddScoped<ICqrsDispatcher, CqrsDispatcher>();
        services.AddScoped<ICommandHandler<PlaceOrderCommand, OrderId>, PlaceOrderHandler>();
        services.AddScoped<ICommandHandler<CancelOrderCommand>, CancelOrderHandler>();
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<ICqrsDispatcher>(), provider.GetRequiredService<Orders>());
    }

    [Fact]
    public async Task Placing_an_order_returns_its_id()
    {
        var (dispatcher, orders) = Build();

        var placed = await dispatcher.SendAsync(new PlaceOrderCommand(["tea"]));

        placed.IsSuccess.Should().BeTrue();
        (await orders.GetByIdAsync(placed.Value, default)).Should().NotBeNull();
    }

    [Fact]
    public async Task Placing_an_empty_order_fails_with_the_domain_error()
    {
        var (dispatcher, _) = Build();

        var placed = await dispatcher.SendAsync(new PlaceOrderCommand([]));

        placed.FirstError.Inner.Should().BeOfType<OrderHasNoItems>();
    }

    [Fact]
    public async Task Cancelling_an_order_succeeds_once()
    {
        var (dispatcher, _) = Build();
        var id = (await dispatcher.SendAsync(new PlaceOrderCommand(["tea"]))).Value;

        AppResult first = await dispatcher.SendAsync(new CancelOrderCommand(id, "changed my mind"));
        AppResult second = await dispatcher.SendAsync(new CancelOrderCommand(id, "again"));

        first.IsSuccess.Should().BeTrue();
        second.FirstError.Inner.Should().BeOfType<OrderAlreadyCancelled>().Which.OrderId.Should().Be(id);
    }

    [Fact]
    public async Task Cancelling_an_unknown_order_fails_with_the_error_the_handler_returned()
    {
        var (dispatcher, _) = Build();
        var unknown = OrderId.New();

        var cancelled = await dispatcher.SendAsync(new CancelOrderCommand(unknown, "why not"));

        cancelled.FirstError.Inner.Should().BeOfType<OrderNotFound>().Which.OrderId.Should().Be(unknown);
        cancelled.FirstError.Code.Should().Be("orders.order.not-found");
    }
}
