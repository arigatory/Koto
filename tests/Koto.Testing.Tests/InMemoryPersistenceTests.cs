using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// Storage in memory that behaves like a unit of work (probe-a п.4): writes land on commit, a commit releases the
/// aggregates' domain events, a rollback discards both — so a prototype or a console does not accumulate events.
/// </summary>
public class InMemoryPersistenceTests
{
    private sealed record CardIssued(Guid CardId) : DomainEvent;

    private sealed class Card : AggregateRoot<Guid>
    {
        private Card(Guid id) : base(id) { }

        public bool Blocked { get; private set; }

        public static Card Issue()
        {
            var card = new Card(Guid.NewGuid());
            card.AddDomainEvent(new CardIssued(card.Id));
            return card;
        }

        public void Block() => Blocked = true;
    }

    private interface ICards : IRepository<Card, Guid>
    {
        IReadOnlyList<Card> Blocked();
    }

    private sealed class InMemoryCards(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Card, Guid>(unitOfWork), ICards
    {
        public IReadOnlyList<Card> Blocked() => All.Where(card => card.Blocked).ToList();
    }

    [Fact]
    public async Task A_commit_stores_what_was_added_and_releases_its_events()
    {
        var unitOfWork = new InMemoryUnitOfWork();
        var cards = new InMemoryCards(unitOfWork);
        var card = Card.Issue();

        await unitOfWork.BeginTransactionAsync();
        cards.Add(card);
        await unitOfWork.CommitAsync();

        card.DomainEvents.Should().BeEmpty();
        unitOfWork.CommittedEvents.Should().Equal(new CardIssued(card.Id));
        (await new InMemoryCards(new InMemoryUnitOfWork(unitOfWork.Store)).GetByIdAsync(card.Id)).Should().BeSameAs(card);
    }

    [Fact]
    public async Task Until_the_commit_only_the_same_unit_of_work_sees_the_change()
    {
        var store = new InMemoryStore();
        var writing = new InMemoryUnitOfWork(store);
        var card = Card.Issue();

        await writing.BeginTransactionAsync();
        new InMemoryCards(writing).Add(card);

        (await new InMemoryCards(writing).GetByIdAsync(card.Id)).Should().BeSameAs(card);
        (await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(card.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_rollback_discards_the_changes_and_the_events()
    {
        var unitOfWork = new InMemoryUnitOfWork();
        var cards = new InMemoryCards(unitOfWork);
        var card = Card.Issue();

        await unitOfWork.BeginTransactionAsync();
        cards.Add(card);
        await unitOfWork.RollbackAsync();

        card.DomainEvents.Should().BeEmpty();
        unitOfWork.CommittedEvents.Should().BeEmpty();
        (await cards.GetByIdAsync(card.Id)).Should().BeNull();
        unitOfWork.HasActiveTransaction.Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_lands_on_commit_and_extra_queries_read_All()
    {
        var unitOfWork = new InMemoryUnitOfWork();
        var cards = new InMemoryCards(unitOfWork);
        var kept = Card.Issue();
        var removed = Card.Issue();
        cards.Add(kept);
        cards.Add(removed);
        await unitOfWork.CommitAsync();

        kept.Block();
        cards.Delete(removed);
        await unitOfWork.CommitAsync();

        cards.Blocked().Should().Equal(kept);
        (await cards.GetByIdAsync(removed.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Registered_in_a_container_the_store_outlives_the_scope()
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<ICards, InMemoryCards>();
        await using var provider = services.BuildServiceProvider();
        var card = Card.Issue();

        using (var scope = provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ICards>().Add(card);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        using (var scope = provider.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<ICards>().GetByIdAsync(card.Id)).Should().BeSameAs(card);
        }
    }
}
