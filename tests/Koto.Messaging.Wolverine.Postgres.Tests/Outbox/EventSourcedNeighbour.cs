using Koto.Domain;

namespace Koto.Messaging.Wolverine.Postgres.Tests.Outbox;

// Re-review runtime N7: an event-sourced aggregate (Marten) beside the EF Core one in the same assembly. Its events are
// stored in its stream, not published through Wolverine, so they need no handler; the outbox check demanded one.

public sealed record LedgerId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record LedgerOpened(LedgerId LedgerId) : DomainEvent;

public sealed record CoinsMoved(LedgerId LedgerId, int Coins) : DomainEvent;

public sealed class Ledger : EventSourcedAggregateRoot<LedgerId>
{
    private Ledger()
    {
    }

    public int Coins { get; private set; }

    public static Ledger Open(LedgerId id)
    {
        var ledger = new Ledger();
        ledger.RaiseEvent(new LedgerOpened(id));
        return ledger;
    }

    public void Move(int coins) => RaiseEvent(new CoinsMoved(Id, coins));

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case LedgerOpened opened:
                Id = opened.LedgerId;
                break;
            case CoinsMoved moved:
                Coins += moved.Coins;
                break;
        }
    }
}
