using Koto.Domain;

namespace PureDomain.Orders;

public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static OrderId New() => new(Guid.NewGuid());
}

public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("orders.order.already-cancelled", "The order is already cancelled.");

public sealed record OrderCancelledDomainEvent(OrderId OrderId, string Reason) : DomainEvent;

public sealed record OrderNoteChanged(OrderId OrderId, string? Note, int? Priority) : DomainEvent;

/// <summary>A state-based aggregate: plain C#, Koto.Domain and nothing else.</summary>
public sealed class Order : AggregateRoot<OrderId>
{
    private Order(OrderId id) : base(id) { }

    public bool IsCancelled { get; private set; }

    public static Order Place() => new(OrderId.New());

    public Result Cancel(string reason)
    {
        if (IsCancelled) return new OrderAlreadyCancelled(Id);

        IsCancelled = true;
        AddDomainEvent(new OrderCancelledDomainEvent(Id, reason));
        return Result.Ok;
    }

    public string? Note { get; private set; }

    public void ChangeNote(string? note, int? priority)
    {
        Note = note;
        AddDomainEvent(new OrderNoteChanged(Id, note, priority));
    }

    public IReadOnlyList<string?> Tags(OrderId? after) => [];
}
