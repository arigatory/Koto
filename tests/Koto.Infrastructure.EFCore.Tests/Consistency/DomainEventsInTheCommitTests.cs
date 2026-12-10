using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

// --- A shop without Wolverine: an order reserves stock through a domain event handler (ADR-040) ---

public sealed record PickId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static PickId New() => new(Guid.NewGuid());
}

public sealed record ShelfItemId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static ShelfItemId New() => new(Guid.NewGuid());
}

public sealed record ItemPicked(PickId Pick, ShelfItemId Item, int Quantity) : DomainEvent;

public sealed record StockRanOut(ShelfItemId Item, int Left, int Wanted) : Error("stock.item.ran-out", "Not enough items left.");

public sealed class Pick : AggregateRoot<PickId>
{
    private Pick() { }

    public ShelfItemId Item { get; private set; } = null!;

    public int Quantity { get; private set; }

    public static Pick Of(ShelfItemId item, int quantity)
    {
        var pick = new Pick { Id = PickId.New(), Item = item, Quantity = quantity };
        pick.AddDomainEvent(new ItemPicked(pick.Id, item, quantity));
        return pick;
    }
}

public sealed class ShelfItem : AggregateRoot<ShelfItemId>
{
    private ShelfItem() { }

    public int Left { get; private set; }

    public static ShelfItem Stock(ShelfItemId id, int left) => new() { Id = id, Left = left };

    public Result Take(int quantity)
    {
        if (quantity > Left)
            return new StockRanOut(Id, Left, quantity);
        Left -= quantity;
        return Result.Ok;
    }
}

public sealed class StockDb(DbContextOptions<StockDb> options) : KotoDbContext(options)
{
    public DbSet<Pick> Picks => Set<Pick>();

    public DbSet<ShelfItem> Items => Set<ShelfItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Pick>(b =>
        {
            b.ToTable("picks");
            b.HasKey(p => p.Id);
        });
        modelBuilder.Entity<ShelfItem>(b =>
        {
            b.ToTable("shelf_items");
            b.HasKey(i => i.Id);
        });
    }
}

public sealed record PickItem(PickId Pick, ShelfItemId Item, int Quantity) : ICommand;

public sealed class PickItemHandler(IRepository<Pick, PickId> picks) : ICommandHandler<PickItem>
{
    public Task<AppResult> HandleAsync(PickItem command, CancellationToken ct = default)
    {
        picks.Add(Pick.Of(command.Item, command.Quantity));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>The rule over two aggregates: a pick takes the items off the shelf, or the pick does not happen.</summary>
public sealed class TakeItOffTheShelf(IRepository<ShelfItem, ShelfItemId> items, StockDb db) : IDomainEventHandler<ItemPicked>
{
    public static readonly ConcurrentDictionary<PickId, int> PicksSeenInTheDatabase = new();
    public static readonly ConcurrentDictionary<ShelfItemId, int> Runs = new();

    /// <summary>Items whose first pick loses a race: another request touches the item's row meanwhile.</summary>
    public static readonly ConcurrentDictionary<ShelfItemId, string> RivalOnce = new();

    public async Task<AppResult> HandleAsync(ItemPicked picked, CancellationToken ct)
    {
        Runs.AddOrUpdate(picked.Item, 1, (_, n) => n + 1);
        // The pick was saved into the open transaction before the handler ran: a query of its own sees it.
        PicksSeenInTheDatabase[picked.Pick] = await db.Picks.AsNoTracking().CountAsync(p => p.Id == picked.Pick, ct);
        var item = (await items.GetByIdAsync(picked.Item, ct))!;
        if (RivalOnce.TryRemove(picked.Item, out var connectionString))
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var touch = new NpgsqlCommand("""UPDATE shelf_items SET "Left" = "Left" WHERE "Id" = $1""", connection);
            touch.Parameters.AddWithValue(picked.Item.Value);
            await touch.ExecuteNonQueryAsync(ct);
        }

        return item.Take(picked.Quantity);
    }
}

public sealed record AnnouncePick(ShelfItemId Item) : ICommand;

public sealed record PickAnnounced : IntegrationEvent
{
    public const string Topic = "stock.pick-announced";
}

public sealed class AnnouncePickHandler(IRepository<Pick, PickId> picks, IUnitOfWork unitOfWork) : ICommandHandler<AnnouncePick>
{
    public Task<AppResult> HandleAsync(AnnouncePick command, CancellationToken ct = default)
    {
        picks.Add(Pick.Of(command.Item, 1));
        ((IIntegrationEventOutbox)unitOfWork).Enqueue(new PickAnnounced { OccurredAt = DateTimeOffset.UnixEpoch });
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>
/// ADR-040 on EF Core without Wolverine (<c>AddKotoEFCoreWithoutOutbox</c>): the handlers of the domain events run
/// inside the commit of the unit of work, change a second aggregate in the same transaction, and a refusal rolls the
/// whole command back.
/// </summary>
public sealed class DomainEventsInTheCommitTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<StockDb>(o => o.UseNpgsql(_postgres.GetConnectionString()));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<PickItem>, PickItemHandler>();
        services.AddTransient<ICommandHandler<AnnouncePick>, AnnouncePickHandler>();
        services.AddTransient<IDomainEventHandler<ItemPicked>, TakeItOffTheShelf>();
        _services = services.BuildServiceProvider(validateScopes: true);

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<StockDb>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    private async Task<ShelfItemId> Stock(int left)
    {
        var id = ShelfItemId.New();
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""INSERT INTO shelf_items ("Id", "Left") VALUES ($1, $2)""", connection);
        command.Parameters.AddWithValue(id.Value);
        command.Parameters.AddWithValue(left);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    private async Task<long> Scalar(string sql, Guid id)
    {
        await using var connection = new NpgsqlConnection(_postgres.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue(id);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private Task<long> Left(ShelfItemId item) => Scalar("""SELECT "Left" FROM shelf_items WHERE "Id" = $1""", item.Value);

    private Task<long> PicksOf(ShelfItemId item) => Scalar("""SELECT count(*) FROM picks WHERE "Item" = $1""", item.Value);

    private async Task<AppResult> Send(ICommand command)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    [Fact]
    public async Task A_handler_changes_the_second_aggregate_in_the_transaction_of_the_command()
    {
        var item = await Stock(left: 5);
        var pick = PickId.New();

        var result = await Send(new PickItem(pick, item, 2));

        result.IsSuccess.Should().BeTrue();
        (await Left(item)).Should().Be(3);
        (await PicksOf(item)).Should().Be(1);
    }

    [Fact]
    public async Task A_refusal_of_the_handler_rolls_both_aggregates_back_and_answers_the_command()
    {
        var item = await Stock(left: 1);

        var result = await Send(new PickItem(PickId.New(), item, 2));

        result.FirstError.Code.Should().Be("stock.item.ran-out");
        (await Left(item)).Should().Be(1);
        (await PicksOf(item)).Should().Be(0, "the pick is rolled back with the refusal");
    }

    [Fact]
    public async Task A_command_repeated_after_a_conflict_in_its_handler_runs_the_handler_again_and_commits_once()
    {
        var item = await Stock(left: 5);
        var pick = PickId.New();
        TakeItOffTheShelf.RivalOnce[item] = _postgres.GetConnectionString();

        var result = await Send(new PickItem(pick, item, 2));

        result.IsSuccess.Should().BeTrue();
        TakeItOffTheShelf.Runs[item].Should().Be(2, "the repeat runs the handler again");
        (await Left(item)).Should().Be(3, "one set of changes commits");
        (await PicksOf(item)).Should().Be(1);
    }

    [Fact]
    public async Task The_handler_sees_the_changes_of_the_command_in_its_own_query()
    {
        var item = await Stock(left: 5);
        await using var scope = _services.CreateAsyncScope();
        var picks = scope.ServiceProvider.GetRequiredService<IRepository<Pick, PickId>>();
        var pick = Pick.Of(item, 1);
        picks.Add(pick);

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        TakeItOffTheShelf.PicksSeenInTheDatabase[pick.Id].Should().Be(1);
    }

    [Fact]
    public async Task A_direct_commit_outside_a_command_runs_the_handlers_too()
    {
        var item = await Stock(left: 5);
        await using (var scope = _services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IRepository<Pick, PickId>>().Add(Pick.Of(item, 4));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        (await Left(item)).Should().Be(1);
    }

    [Fact]
    public async Task A_direct_commit_that_a_handler_refuses_throws_and_saves_nothing()
    {
        var item = await Stock(left: 1);
        await using (var scope = _services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IRepository<Pick, PickId>>().Add(Pick.Of(item, 3));

            var commit = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

            (await commit.Should().ThrowAsync<DomainEventRefusedException>())
                .Which.Errors.Single().Code.Should().Be("stock.item.ran-out");
        }

        (await PicksOf(item)).Should().Be(0);
        (await Left(item)).Should().Be(1);
    }

    [Fact]
    public async Task An_integration_event_without_an_outbox_stops_the_commit_with_an_explanation()
    {
        var item = await Stock(left: 5);

        var act = () => Send(new AnnouncePick(item));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(PickAnnounced)}*")
            .WithMessage("*IDbContextOutbox*");
        (await PicksOf(item)).Should().Be(0);
        (await Left(item)).Should().Be(5, "the domain event handler's change is rolled back with the rest");
    }
}
