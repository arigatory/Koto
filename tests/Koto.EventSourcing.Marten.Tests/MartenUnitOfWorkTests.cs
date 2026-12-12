using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace Koto.EventSourcing.Marten.Tests;

// --- Мини-домен: два счёта, перевод между ними должен быть атомарным ---

public sealed record AccountId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static AccountId New() => new(Guid.NewGuid());
}

[NoHandler]
public sealed record AccountOpened(Guid AccountId) : DomainEvent;

[NoHandler]
public sealed record CoinsMoved(Guid AccountId, int Delta) : DomainEvent;

public sealed class Account : EventSourcedAggregateRoot<AccountId>
{
    public int Balance { get; private set; }

    private Account()
    {
    }

    public static Account Open() => Open(Guid.NewGuid());

    public static Account Open(Guid id)
    {
        var account = new Account();
        account.RaiseEvent(new AccountOpened(id));
        return account;
    }

    public void Move(int delta) => RaiseEvent(new CoinsMoved(Id?.Value ?? Guid.Empty, delta));

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case AccountOpened opened:
                Id = new AccountId(opened.AccountId);
                break;
            case CoinsMoved moved:
                Balance += moved.Delta;
                break;
        }
    }
}

public sealed record ProcessedOperation(string Id);

/// <summary>A document nobody registered with Marten (<c>opts.Schema.For&lt;T&gt;()</c>).</summary>
public sealed record UnregisteredNote(string Id);

public sealed class MartenUnitOfWorkTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithImage("postgres:17-alpine")
        .Build();

    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        var services = new ServiceCollection();
        services.AddKotoMartenWithoutOutbox(_postgres.GetConnectionString(), o => o.Schema.For<ProcessedOperation>());
        _provider = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Two_streams_and_a_document_commit_atomically()
    {
        var (from, to) = (Account.Open(), Account.Open());
        from.Move(-100);
        to.Move(100);

        await using (var scope = _provider.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider
                .GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

            repo.Append(from);
            repo.Append(to);
            session.Store(new ProcessedOperation("transfer:42"));

            await uow.CommitAsync();
        }

        from.UncommittedEvents.Should().BeEmpty("после коммита события очищены");
        to.UncommittedEvents.Should().BeEmpty();

        await using var readScope = _provider.CreateAsyncScope();
        var readRepo = readScope.ServiceProvider
            .GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var query = readScope.ServiceProvider.GetRequiredService<IQuerySession>();

        (await readRepo.GetByIdAsync(from.Id))!.Balance.Should().Be(-100);
        (await readRepo.GetByIdAsync(to.Id))!.Balance.Should().Be(100);
        (await query.LoadAsync<ProcessedOperation>("transfer:42")).Should().NotBeNull();
    }

    [Fact]
    public async Task Rollback_discards_staged_events_and_documents()
    {
        var account = Account.Open();
        account.Move(50);

        await using (var scope = _provider.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider
                .GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

            repo.Append(account);
            session.Store(new ProcessedOperation("doomed:1"));

            await uow.RollbackAsync();
            await session.SaveChangesAsync(); // после отката сохранять нечего
        }

        account.UncommittedEvents.Should().NotBeEmpty("события не сохранены — не должны быть очищены");

        await using var readScope = _provider.CreateAsyncScope();
        var readRepo = readScope.ServiceProvider
            .GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        var query = readScope.ServiceProvider.GetRequiredService<IQuerySession>();

        (await readRepo.GetByIdAsync(account.Id)).Should().BeNull();
        (await query.LoadAsync<ProcessedOperation>("doomed:1")).Should().BeNull();
    }

    // ADR-040: until the commit, the unit of work's own copy is what the repository returns (a domain event handler
    // sees the change the command made); the stream is written only by the commit.
    [Fact]
    public async Task The_repository_returns_the_staged_aggregate_until_the_commit()
    {
        var account = Account.Open();
        account.Move(10);

        await using var scope = _provider.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>();
        repo.Append(account);

        (await repo.GetByIdAsync(account.Id)).Should().BeSameAs(account);
        await using (var other = _provider.CreateAsyncScope())
        {
            (await other.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id))
                .Should().BeNull("nothing is written before the commit");
        }

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        account.UncommittedEvents.Should().BeEmpty();
        await using var read = _provider.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id))!
            .Balance.Should().Be(10);
    }

    // review4-runtime 6: Append stages the aggregate for the unit of work; a save of the session past it used to write
    // nothing and say nothing. It throws now, as KotoDbContext.SaveChanges does over aggregates with events.
    [Fact]
    public async Task Saving_the_session_past_the_unit_of_work_with_a_staged_aggregate_throws()
    {
        var account = Account.Open();
        account.Move(5);

        await using (var scope = _provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
            var save = () => scope.ServiceProvider.GetRequiredService<IDocumentSession>().SaveChangesAsync();

            (await save.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("*Account*AccountOpened, CoinsMoved*")
                .WithMessage("*IUnitOfWork.CommitAsync*");

            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        await using var read = _provider.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id))!
            .Balance.Should().Be(5, "the unit of work still commits what was staged");
    }

    // review4-runtime 7: outside Development Marten does not create tables, so a document type the service did not
    // register failed with 42P01 at its first request in production only. The commit refuses it in every environment,
    // with the line to add, before anything is written.
    [Fact]
    public async Task A_commit_with_a_document_type_that_was_not_registered_throws_and_writes_nothing()
    {
        var account = Account.Open();

        await using (var scope = _provider.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().Append(account);
            scope.ServiceProvider.GetRequiredService<IDocumentSession>().Store(new UnregisteredNote("note:1"));
            var commit = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

            (await commit.Should().ThrowAsync<InvalidOperationException>())
                .WithMessage("*UnregisteredNote*")
                .WithMessage("*opts.Schema.For<UnregisteredNote>()*");
        }

        await using var read = _provider.CreateAsyncScope();
        (await read.ServiceProvider.GetRequiredService<IEventSourcedRepository<Account, AccountId>>().GetByIdAsync(account.Id))
            .Should().BeNull();
    }
}
