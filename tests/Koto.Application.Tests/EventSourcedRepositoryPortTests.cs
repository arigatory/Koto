using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Application.Tests;

/// <summary>
/// The repository of an event-sourced aggregate is a port of the application layer, like IRepository (ADR-005):
/// a handler that loads one must not make the application reference Marten.
/// </summary>
public class EventSourcedRepositoryPortTests
{
    private sealed record WalletId(Guid Value) : StronglyTypedId<Guid>(Value);

    [NoHandler]
    private sealed record Credited(Guid WalletId, int Coins) : DomainEvent;

    private sealed class Wallet : EventSourcedAggregateRoot<WalletId>
    {
        public int Coins { get; private set; }

        protected override void Apply(IDomainEvent @event)
        {
            if (@event is Credited credited)
            {
                Id = new WalletId(credited.WalletId);
                Coins += credited.Coins;
            }
        }
    }

    // What a handler of such an aggregate looks like: it depends on the port only.
    private sealed class ShowBalance(IEventSourcedRepository<Wallet, WalletId> wallets)
    {
        public async Task<int?> HandleAsync(WalletId id) => (await wallets.GetByIdAsync(id))?.Coins;
    }

    [Fact]
    public void The_port_lives_in_Koto_Application()
    {
        typeof(IEventSourcedRepository<,>).Assembly.GetName().Name.Should().Be("Koto.Application");
        typeof(ShowBalance).Assembly.GetReferencedAssemblies().Select(a => a.Name)
            .Should().NotContain(name => name!.StartsWith("Marten") || name.StartsWith("Koto.EventSourcing"));
    }
}
