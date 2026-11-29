using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Domain.Tests;

public sealed class EventSourcedAggregateRootTests
{
    private sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value);

    private sealed record OrderPlaced(decimal Total) : DomainEvent;

    private sealed record OrderShipped : DomainEvent;

    private sealed class Order : EventSourcedAggregateRoot<OrderId>
    {
        private Order() { }

        public decimal Total { get; private set; }
        public bool IsShipped { get; private set; }

        public static Order Place(decimal total)
        {
            var order = new Order();
            order.RaiseEvent(new OrderPlaced(total));
            return order;
        }

        public void Ship() => RaiseEvent(new OrderShipped());

        protected override void Apply(IDomainEvent @event)
        {
            switch (@event)
            {
                case OrderPlaced e: Total = e.Total; break;
                case OrderShipped: IsShipped = true; break;
            }
        }
    }

    [Fact]
    public void RaiseEvent_applies_state_and_records_uncommitted()
    {
        var order = Order.Place(99.50m);

        order.Total.Should().Be(99.50m);
        order.UncommittedEvents.Should().HaveCount(1);
        order.UncommittedEvents[0].Should().BeOfType<OrderPlaced>();
    }

    [Fact]
    public void Multiple_events_accumulate_correctly()
    {
        var order = Order.Place(50m);
        order.Ship();

        order.IsShipped.Should().BeTrue();
        order.UncommittedEvents.Should().HaveCount(2);
    }

    [Fact]
    public void ClearUncommittedEvents_empties_the_list()
    {
        var order = Order.Place(10m);
        order.ClearUncommittedEvents();

        order.UncommittedEvents.Should().BeEmpty();
    }

    [Fact]
    public void Reconstitute_replays_events_in_order()
    {
        var events = new IDomainEvent[]
        {
            new OrderPlaced(55m),
            new OrderShipped(),
        };

        var order = EventSourcedAggregateRoot<OrderId>.Reconstitute<Order>(events);

        order.Total.Should().Be(55m);
        order.IsShipped.Should().BeTrue();
        order.UncommittedEvents.Should().BeEmpty();
    }

    [Fact]
    public void Reconstituted_aggregate_has_no_uncommitted_events()
    {
        var events = new IDomainEvent[]
        {
            new OrderPlaced(100m),
        };

        var order = EventSourcedAggregateRoot<OrderId>.Reconstitute<Order>(events);
        order.UncommittedEvents.Should().BeEmpty();
    }

    [Fact]
    public void Is_tracked_through_the_non_generic_view()
    {
        IEventSourcedAggregate order = Order.Place(10m);

        order.UncommittedEvents.Should().ContainSingle();
        order.ClearUncommittedEvents();
        order.UncommittedEvents.Should().BeEmpty();
    }

    // The point of the move (P0-1 of the 2026-11 review): a domain needs nothing but Koto.Domain to be event-sourced.
    [Fact]
    public void Lives_in_the_domain_assembly_and_namespace()
    {
        typeof(EventSourcedAggregateRoot<>).Assembly.Should().BeSameAs(typeof(AggregateRoot<>).Assembly);
        typeof(EventSourcedAggregateRoot<>).Namespace.Should().Be("Koto.Domain");
        typeof(IEventSourcedAggregate).Namespace.Should().Be("Koto.Domain");
    }
}
