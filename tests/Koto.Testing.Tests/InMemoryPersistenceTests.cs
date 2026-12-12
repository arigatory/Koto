using System.Data;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// Storage in memory that behaves like a database (probe-a п.4, reprobe-a Н1): every unit of work works on its own copy
/// of an aggregate, writes land on commit, a commit releases the aggregates' domain events, a rollback discards the
/// changes and the events, and a commit over a change another unit of work committed first is a conflict. Integration
/// events leave with the commit, as through an outbox, and a rollback drops them (probe4-transfer Н4).
/// </summary>
public class InMemoryPersistenceTests
{
    private sealed record CardIssued(Guid CardId) : DomainEvent;

    private sealed record CardLinked(Guid From, Guid To) : DomainEvent;

    private sealed record CardLinkedV1(Guid From, Guid To) : IntegrationEvent;

    private sealed record CardSharedV1(Guid CardId, string Holder) : IntegrationEvent;

    private sealed record CardIsBlocked(Guid CardId) : Error("cards.card.blocked", "The card is blocked.");

    private sealed class Card : AggregateRoot<Guid>
    {
        private Card(Guid id) : base(id) { }

        private readonly List<string> _holders = [];

        public bool Blocked { get; private set; }

        public IReadOnlyList<string> Holders => _holders;

        public static Card Issue()
        {
            var card = new Card(Guid.NewGuid());
            card.AddDomainEvent(new CardIssued(card.Id));
            return card;
        }

        public void Block() => Blocked = true;

        public void Share(string holder) => _holders.Add(holder);

        public void LinkTo(Guid other)
        {
            _holders.Add($"link:{other}");
            AddDomainEvent(new CardLinked(Id, other));
        }
    }

    /// <summary>A rule over two cards (ADR-040): the linked card gets the holder, a blocked one refuses the link.</summary>
    private sealed class ShareWithTheLinkedCard(ICards cards) : IDomainEventHandler<CardLinked>
    {
        public async Task<AppResult> HandleAsync(CardLinked linked, CancellationToken ct)
        {
            var other = (await cards.GetByIdAsync(linked.To, ct))!;
            if (other.Blocked)
                return new CardIsBlocked(other.Id);
            other.Share($"linked:{linked.From}");
            return AppResult.Ok;
        }
    }

    /// <summary>Other services hear about a link; it runs before the handler that may refuse the link.</summary>
    private sealed class AnnounceTheLink(IIntegrationEventPublisher publisher) : IDomainEventHandler<CardLinked>
    {
        public async Task<AppResult> HandleAsync(CardLinked linked, CancellationToken ct)
        {
            await publisher.PublishAsync(new CardLinkedV1(linked.From, linked.To) { OccurredAt = DateTimeOffset.UnixEpoch }, ct);
            return AppResult.Ok;
        }
    }

    private interface ICards : IRepository<Card, Guid>
    {
        IReadOnlyList<Card> Blocked();
    }

    private sealed class InMemoryCards(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Card, Guid>(unitOfWork), ICards
    {
        public IReadOnlyList<Card> Blocked() => Where(card => card.Blocked).ToList();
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
        var loaded = await new InMemoryCards(new InMemoryUnitOfWork(unitOfWork.Store)).GetByIdAsync(card.Id);
        loaded.Should().NotBeNull().And.NotBeSameAs(card, "another unit of work reads its own copy, as from a database");
        loaded!.Id.Should().Be(card.Id);
        loaded.DomainEvents.Should().BeEmpty();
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
    }

    [Fact]
    public async Task A_delete_lands_on_commit_and_extra_queries_see_it()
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
    public async Task A_query_copies_only_what_it_finds_and_works_on_the_copies()
    {
        // probe3-a Н2: `All` copied every stored aggregate into each unit of work — a query over a shelf of 1 000
        // books cost 1.7 ms and 4 MB per command. A query copies only the aggregates it returns.
        var store = new InMemoryStore();
        var seed = new InMemoryUnitOfWork(store);
        var seeding = new InMemoryCards(seed);
        await seed.BeginTransactionAsync();
        for (var i = 0; i < 1_000; i++) seeding.Add(Card.Issue());
        var blocked = Card.Issue();
        blocked.Block();
        seeding.Add(blocked);
        await seed.CommitAsync();

        var unitOfWork = new InMemoryUnitOfWork(store);
        var cards = new InMemoryCards(unitOfWork);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var found = cards.Blocked();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        found.Select(card => card.Id).Should().Equal(blocked.Id);
        allocated.Should().BeLessThan(200_000, "a query copies what it returns, not the whole store");
        found[0].Should().BeSameAs(await cards.GetByIdAsync(blocked.Id), "within one unit of work an aggregate is one instance");

        found[0].Share("anna");
        (await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(blocked.Id))!.Holders.Should().BeEmpty();
        var mine = Card.Issue();
        mine.Block();
        cards.Add(mine);
        cards.Blocked().Should().HaveCount(2, "a query sees the unit of work's own changes");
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
            (await scope.ServiceProvider.GetRequiredService<ICards>().GetByIdAsync(card.Id))!.Id.Should().Be(card.Id);
        }
    }

    [Fact]
    public async Task A_rollback_undoes_the_changes_made_to_a_loaded_aggregate()
    {
        // reprobe-a Н1: the unit of work that rolled back must not leave its change for the next one.
        var store = await StoreWith(Card.Issue(), out var id);
        var failing = new InMemoryUnitOfWork(store);

        await failing.BeginTransactionAsync();
        var card = await new InMemoryCards(failing).GetByIdAsync(id);
        card!.Block();
        card.Share("ann");
        await failing.RollbackAsync();

        var next = await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(id);
        next!.Blocked.Should().BeFalse();
        next.Holders.Should().BeEmpty();
        (await new InMemoryCards(failing).GetByIdAsync(id))!.Blocked.Should().BeFalse("after a rollback the unit of work reads again");
    }

    [Fact]
    public async Task Every_unit_of_work_reads_its_own_copy_and_within_one_the_same_instance()
    {
        var store = await StoreWith(Card.Issue(), out var id);
        var first = new InMemoryUnitOfWork(store);
        var second = new InMemoryUnitOfWork(store);

        var a = await new InMemoryCards(first).GetByIdAsync(id);
        var again = await new InMemoryCards(first).GetByIdAsync(id);
        var b = await new InMemoryCards(second).GetByIdAsync(id);
        a!.Share("ann");

        again.Should().BeSameAs(a);
        b.Should().NotBeSameAs(a);
        b!.Holders.Should().BeEmpty("a change is not seen by another unit of work before it is committed");
        new InMemoryCards(second).Blocked().Should().BeEmpty();
    }

    [Fact]
    public async Task Committing_over_a_change_committed_first_is_a_conflict_like_in_a_database()
    {
        var store = await StoreWith(Card.Issue(), out var id);
        var first = new InMemoryUnitOfWork(store);
        var second = new InMemoryUnitOfWork(store);
        (await new InMemoryCards(first).GetByIdAsync(id))!.Share("ann");
        (await new InMemoryCards(second).GetByIdAsync(id))!.Share("bob");

        await first.CommitAsync();
        var late = () => second.CommitAsync();

        await late.Should().ThrowAsync<DBConcurrencyException>();
        (await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(id))!.Holders.Should().Equal("ann");
    }

    [Fact]
    public async Task Reading_an_aggregate_another_unit_of_work_changes_is_no_conflict()
    {
        var store = await StoreWith(Card.Issue(), out var id);
        var reading = new InMemoryUnitOfWork(store);
        var writing = new InMemoryUnitOfWork(store);
        _ = await new InMemoryCards(reading).GetByIdAsync(id);
        (await new InMemoryCards(writing).GetByIdAsync(id))!.Block();

        await writing.CommitAsync();
        var commit = () => reading.CommitAsync();

        await commit.Should().NotThrowAsync();
        (await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(id))!.Blocked.Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_what_another_unit_of_work_changed_first_is_a_conflict_too()
    {
        var store = await StoreWith(Card.Issue(), out var id);
        var deleting = new InMemoryUnitOfWork(store);
        var changing = new InMemoryUnitOfWork(store);
        new InMemoryCards(deleting).Delete((await new InMemoryCards(deleting).GetByIdAsync(id))!);
        (await new InMemoryCards(changing).GetByIdAsync(id))!.Block();

        await changing.CommitAsync();
        var delete = () => deleting.CommitAsync();

        await delete.Should().ThrowAsync<DBConcurrencyException>();
    }

    // ── Under the transaction behavior ─────────────────────────────────────────

    private sealed record ShareCardCommand(Guid CardId, string Holder) : ICommand;

    private sealed class ShareCardHandler(ICards cards, IIntegrationEventPublisher publisher) : ICommandHandler<ShareCardCommand>
    {
        public async Task<AppResult> HandleAsync(ShareCardCommand command, CancellationToken ct = default)
        {
            var card = await cards.GetByIdAsync(command.CardId, ct);
            card!.Share(command.Holder);
            await publisher.PublishAsync(new CardSharedV1(command.CardId, command.Holder) { OccurredAt = DateTimeOffset.UnixEpoch }, ct);
            await Task.Yield();
            return AppResult.Ok;
        }
    }

    [Fact]
    public async Task Parallel_commands_on_one_aggregate_are_repeated_after_a_conflict_and_none_is_lost()
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<ICards, InMemoryCards>();
        services.AddScoped<ICommandHandler<ShareCardCommand>, ShareCardHandler>();
        services.AddKotoApplication(behaviors => behaviors.AddTransactionBehavior(maxAttempts: 50));
        await using var provider = services.BuildServiceProvider();
        var card = Card.Issue();
        using (var scope = provider.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ICards>().Add(card);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        var holders = Enumerable.Range(0, 20).Select(i => $"holder-{i}").ToList();
        var results = await Task.WhenAll(holders.Select(async holder =>
        {
            using var scope = provider.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new ShareCardCommand(card.Id, holder));
        }));

        results.Should().OnlyContain(result => result.IsSuccess);
        using var reading = provider.CreateScope();
        var stored = await reading.ServiceProvider.GetRequiredService<ICards>().GetByIdAsync(card.Id);
        stored!.Holders.Should().BeEquivalentTo(holders);
        provider.GetRequiredService<InMemoryStore>().Published.Cast<CardSharedV1>().Select(shared => shared.Holder)
            .Should().BeEquivalentTo(holders, "an attempt that lost the conflict published nothing");
    }

    private static Task<InMemoryStore> StoreWith(Card card, out Guid id)
    {
        id = card.Id;
        return Stored(card);

        static async Task<InMemoryStore> Stored(Card card)
        {
            var unitOfWork = new InMemoryUnitOfWork();
            new InMemoryCards(unitOfWork).Add(card);
            await unitOfWork.CommitAsync();
            return unitOfWork.Store;
        }
    }

    // ── Domain event handlers run at commit, in the unit of work (ADR-040) ──

    private static async Task<(ServiceProvider Provider, Guid From, Guid To)> TwoCards(bool blockTheSecond)
    {
        var services = new ServiceCollection();
        services.AddKotoInMemoryPersistence();
        services.AddScoped<ICards, InMemoryCards>();
        services.AddScoped<IDomainEventHandler<CardLinked>, AnnounceTheLink>();
        services.AddScoped<IDomainEventHandler<CardLinked>, ShareWithTheLinkedCard>();
        var provider = services.BuildServiceProvider();
        var (from, to) = (Card.Issue(), Card.Issue());
        if (blockTheSecond)
            to.Block();
        using var scope = provider.CreateScope();
        var cards = scope.ServiceProvider.GetRequiredService<ICards>();
        cards.Add(from);
        cards.Add(to);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        return (provider, from.Id, to.Id);
    }

    private static async Task LinkAsync(ServiceProvider provider, Guid from, Guid to)
    {
        using var scope = provider.CreateScope();
        var card = await scope.ServiceProvider.GetRequiredService<ICards>().GetByIdAsync(from);
        card!.LinkTo(to);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
    }

    private static async Task<Card> ReadAsync(ServiceProvider provider, Guid id)
    {
        using var scope = provider.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ICards>().GetByIdAsync(id))!;
    }

    [Fact]
    public async Task A_commit_runs_the_domain_event_handlers_and_stores_the_second_aggregate_they_changed()
    {
        var (provider, from, to) = await TwoCards(blockTheSecond: false);
        await using var _ = provider;

        await LinkAsync(provider, from, to);

        (await ReadAsync(provider, from)).Holders.Should().Equal($"link:{to}");
        (await ReadAsync(provider, to)).Holders.Should().Equal($"linked:{from}");
        provider.GetRequiredService<InMemoryStore>().Published.Should().Equal(new CardLinkedV1(from, to) { OccurredAt = DateTimeOffset.UnixEpoch });
    }

    [Fact]
    public async Task A_refusal_of_a_domain_event_handler_leaves_the_store_as_it_was()
    {
        var (provider, from, to) = await TwoCards(blockTheSecond: true);
        await using var _ = provider;

        var act = () => LinkAsync(provider, from, to);

        (await act.Should().ThrowAsync<DomainEventRefusedException>())
            .Which.Errors.Select(e => e.Code).Should().Equal("cards.card.blocked");
        (await ReadAsync(provider, from)).Holders.Should().BeEmpty();
        (await ReadAsync(provider, to)).Holders.Should().BeEmpty();
        provider.GetRequiredService<InMemoryStore>().Published.Should().BeEmpty(
            "the announcement was published before the refusal, and the rollback dropped it with the link");
    }

    [Fact]
    public async Task An_integration_event_waits_for_the_commit_and_a_rollback_drops_it()
    {
        var unitOfWork = new InMemoryUnitOfWork();
        IIntegrationEventPublisher publisher = unitOfWork;

        await publisher.PublishAsync(new CardSharedV1(Guid.NewGuid(), "dropped") { OccurredAt = DateTimeOffset.UnixEpoch });
        unitOfWork.Store.Published.Should().BeEmpty("nothing leaves before the commit");
        await unitOfWork.RollbackAsync();
        await unitOfWork.CommitAsync();
        unitOfWork.Store.Published.Should().BeEmpty("the rollback dropped the event");

        var sent = new CardSharedV1(Guid.NewGuid(), "sent") { OccurredAt = DateTimeOffset.UnixEpoch };
        await publisher.PublishAsync(sent);
        await unitOfWork.CommitAsync();
        await unitOfWork.CommitAsync();
        unitOfWork.Store.Published.Should().Equal(sent);
    }

    [Fact]
    public void The_in_memory_persistence_publishes_through_its_unit_of_work()
    {
        var services = new ServiceCollection().AddKotoInMemoryPersistence();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>()
            .Should().BeSameAs(scope.ServiceProvider.GetRequiredService<InMemoryUnitOfWork>());
    }
}
