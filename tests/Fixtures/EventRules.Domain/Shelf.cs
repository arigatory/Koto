using Koto.Domain;

namespace EventRules.Domain;

public sealed record ShelfId(Guid Value) : StronglyTypedId<Guid>(Value);

/// <summary>Raised by an aggregate a handler of EventRules works with, and nobody handles it: the start stops.</summary>
public sealed record ShelfEmptied(ShelfId Shelf) : DomainEvent;

public sealed class Shelf : AggregateRoot<ShelfId>
{
    public void Empty() => AddDomainEvent(new ShelfEmptied(Id));
}
