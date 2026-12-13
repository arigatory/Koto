using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

// --- Chores of a household: each chore is an aggregate, and a board per household is kept ready for reading (ADR-045) ---

public sealed record ChoreId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static ChoreId New() => new(Guid.NewGuid());
}

public sealed record ChoreAdded(ChoreId Chore, Guid Household) : DomainEvent;

public sealed record ChoreDone(ChoreId Chore, Guid Household) : DomainEvent;

public sealed record BoardIsFrozen(Guid Household) : Error("chores.board.frozen", "This board takes no changes.");

public sealed class Chore : AggregateRoot<ChoreId>
{
    private Chore() { }

    public Guid Household { get; private set; }

    public bool Done { get; private set; }

    public static Chore In(ChoreId id, Guid household)
    {
        var chore = new Chore { Id = id, Household = household };
        chore.AddDomainEvent(new ChoreAdded(id, household));
        return chore;
    }

    public void Finish()
    {
        Done = true;
        AddDomainEvent(new ChoreDone(Id, Household));
    }
}

/// <summary>The read model: one row per household, what its board shows.</summary>
public sealed class ChoreBoard
{
    public Guid Household { get; set; }

    public int Chores { get; set; }

    public int Done { get; set; }
}

public sealed class ChoresDb(DbContextOptions<ChoresDb> options) : KotoDbContext(options)
{
    public DbSet<Chore> Chores => Set<Chore>();

    public DbSet<ChoreBoard> Boards => Set<ChoreBoard>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Chore>(b =>
        {
            b.ToTable("chores");
            b.HasKey(c => c.Id);
        });
        modelBuilder.Entity<ChoreBoard>(b =>
        {
            b.ToTable("chore_boards");
            b.HasKey(board => board.Household);
        });
    }
}

public sealed record AddChore(ChoreId Chore, Guid Household) : ICommand;

public sealed class AddChoreHandler(IRepository<Chore, ChoreId> chores) : ICommandHandler<AddChore>
{
    public Task<AppResult> HandleAsync(AddChore command, CancellationToken ct = default)
    {
        chores.Add(Chore.In(command.Chore, command.Household));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>Finishes several chores at once: several events about one household.</summary>
public sealed record FinishChores(params ChoreId[] Chores) : ICommand;

public sealed class FinishChoresHandler(IRepository<Chore, ChoreId> chores) : ICommandHandler<FinishChores>
{
    /// <summary>How many times the handler ran for a chore: more than once when the command was repeated.</summary>
    public static readonly ConcurrentDictionary<ChoreId, int> Attempts = new();

    public async Task<AppResult> HandleAsync(FinishChores command, CancellationToken ct = default)
    {
        foreach (var id in command.Chores)
        {
            Attempts.AddOrUpdate(id, 1, (_, n) => n + 1);
            (await chores.GetByIdAsync(id, ct))!.Finish();
        }

        return AppResult.Ok;
    }
}

/// <summary>A chore was added or done: the board of its household is stale.</summary>
public sealed class RefreshTheBoard(IReadModels readModels) : IDomainEventHandler<ChoreAdded>, IDomainEventHandler<ChoreDone>
{
    public Task<AppResult> HandleAsync(ChoreAdded added, CancellationToken ct)
    {
        readModels.Refresh<ChoreBoardProjection, Guid>(added.Household);
        return Task.FromResult(AppResult.Ok);
    }

    public Task<AppResult> HandleAsync(ChoreDone done, CancellationToken ct)
    {
        readModels.Refresh<ChoreBoardProjection, Guid>(done.Household);
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>Builds the boards again from the chores as they are in the transaction of the command.</summary>
public sealed class ChoreBoardProjection(ChoresDb db) : IReadModelProjection<Guid>
{
    public static readonly ConcurrentDictionary<Guid, int> Runs = new();

    /// <summary>Households whose board refuses to be refreshed.</summary>
    public static readonly ConcurrentDictionary<Guid, bool> Frozen = new();

    /// <summary>Households whose first refresh stops between its read and its write until the test lets it go.</summary>
    public static readonly ConcurrentDictionary<Guid, Pause> Pauses = new();

    public sealed class Pause
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<Guid> households, CancellationToken ct)
    {
        foreach (var household in households)
        {
            Runs.AddOrUpdate(household, 1, (_, n) => n + 1);
            if (Frozen.ContainsKey(household))
                return new BoardIsFrozen(household);
        }

        // A query of its own: it sees what the command saved into the open transaction, and what others committed.
        var counted = await db.Chores.AsNoTracking()
            .Where(chore => households.Contains(chore.Household))
            .GroupBy(chore => chore.Household)
            .Select(group => new { Household = group.Key, Chores = group.Count(), Done = group.Count(chore => chore.Done) })
            .ToListAsync(ct);

        foreach (var household in households)
        {
            if (Pauses.TryRemove(household, out var pause))
            {
                pause.Reached.SetResult();
                await pause.Released.Task;
            }
        }

        foreach (var each in counted)
        {
            var board = await db.Boards.FindAsync([each.Household], ct);
            if (board is null)
                db.Boards.Add(board = new ChoreBoard { Household = each.Household });
            board.Chores = each.Chores;
            board.Done = each.Done;
        }

        return AppResult.Ok;
    }
}

/// <summary>
/// ADR-045 on EF Core: the read models a command asked for are refreshed once, inside its commit; what the projection
/// wrote is saved in the same transaction and rolled back with it; two commands that refresh one key at the same time
/// wait for each other, so the row never misses a change.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class ReadModelsInTheCommitTests : IAsyncLifetime
{
    private string _connectionString = "";

    private ServiceProvider _services = null!;

    public async Task InitializeAsync()
    {
        _connectionString = await TestPostgres.CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddKotoEFCoreWithoutOutbox<ChoresDb>(o => o.UseNpgsql(_connectionString));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<AddChore>, AddChoreHandler>();
        services.AddTransient<ICommandHandler<FinishChores>, FinishChoresHandler>();
        services.AddTransient<IDomainEventHandler<ChoreAdded>, RefreshTheBoard>();
        services.AddTransient<IDomainEventHandler<ChoreDone>, RefreshTheBoard>();
        services.AddTransient<ChoreBoardProjection>();
        _services = services.BuildServiceProvider(validateScopes: true);

        await using var scope = _services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ChoresDb>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _services.DisposeAsync();
    }

    private async Task<AppResult> Send(ICommand command)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    private async Task<ChoreId> AChoreIn(Guid household)
    {
        var chore = ChoreId.New();
        (await Send(new AddChore(chore, household))).IsSuccess.Should().BeTrue();
        return chore;
    }

    private async Task<(int Chores, int Done)?> Board(Guid household)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT "Chores", "Done" FROM chore_boards WHERE "Household" = $1""", connection);
        command.Parameters.AddWithValue(household);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? (reader.GetInt32(0), reader.GetInt32(1)) : null;
    }

    private async Task<long> ChoresOf(Guid household)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""SELECT count(*) FROM chores WHERE "Household" = $1""", connection);
        command.Parameters.AddWithValue(household);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task The_read_model_is_written_in_the_transaction_of_the_command()
    {
        var household = Guid.NewGuid();
        var first = await AChoreIn(household);
        await AChoreIn(household);

        var result = await Send(new FinishChores(first));

        result.IsSuccess.Should().BeTrue();
        (await Board(household)).Should().Be((2, 1));
    }

    [Fact]
    public async Task Several_events_about_one_key_refresh_it_once()
    {
        var household = Guid.NewGuid();
        var chores = new[] { await AChoreIn(household), await AChoreIn(household), await AChoreIn(household) };
        var before = ChoreBoardProjection.Runs[household];

        var result = await Send(new FinishChores(chores));

        result.IsSuccess.Should().BeTrue();
        (ChoreBoardProjection.Runs[household] - before).Should().Be(1, "three chores done raise three events about one board");
        (await Board(household)).Should().Be((3, 3));
    }

    [Fact]
    public async Task A_command_over_several_keys_refreshes_each_of_them()
    {
        var (first, second, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var chores = new[] { await AChoreIn(first), await AChoreIn(second), await AChoreIn(third) };

        var result = await Send(new FinishChores(chores));

        result.IsSuccess.Should().BeTrue();
        (await Board(first)).Should().Be((1, 1));
        (await Board(second)).Should().Be((1, 1));
        (await Board(third)).Should().Be((1, 1));
    }

    [Fact]
    public async Task A_refusal_of_the_projection_rolls_the_command_back_and_answers_it()
    {
        var household = Guid.NewGuid();
        await AChoreIn(household);
        ChoreBoardProjection.Frozen[household] = true;

        var result = await Send(new AddChore(ChoreId.New(), household));

        result.FirstError.Code.Should().Be("chores.board.frozen");
        (await ChoresOf(household)).Should().Be(1, "the chore is rolled back with the refusal");
        (await Board(household)).Should().Be((1, 0));
    }

    [Fact]
    public async Task A_direct_commit_outside_a_command_refreshes_too()
    {
        var household = Guid.NewGuid();
        await using (var scope = _services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<IRepository<Chore, ChoreId>>().Add(Chore.In(ChoreId.New(), household));
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
        }

        (await Board(household)).Should().Be((1, 0));
    }

    [Fact]
    public async Task Two_commands_that_refresh_one_key_at_the_same_time_leave_a_row_that_shows_both()
    {
        var household = Guid.NewGuid();
        var first = await AChoreIn(household);
        var second = await AChoreIn(household);
        var runsBefore = ChoreBoardProjection.Runs[household];
        var pause = ChoreBoardProjection.Pauses[household] = new ChoreBoardProjection.Pause();

        // The first command has read the chores (its own is done, the other is not) and stops before it writes.
        var finishingTheFirst = Send(new FinishChores(first));
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The second saves its chore and waits for the key: its projection does not start.
        var finishingTheSecond = Send(new FinishChores(second));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        (ChoreBoardProjection.Runs[household] - runsBefore).Should().Be(1, "the second command waits for the key of the board");

        pause.Released.SetResult();
        (await finishingTheFirst).IsSuccess.Should().BeTrue();
        (await finishingTheSecond).IsSuccess.Should().BeTrue();

        // Without the lock the second would have counted before the first committed, and the board would say 1.
        (await Board(household)).Should().Be((2, 2));
    }

    [Fact]
    public async Task A_key_held_longer_than_two_seconds_is_a_lost_race_and_the_command_repeats()
    {
        var household = Guid.NewGuid();
        var first = await AChoreIn(household);
        var second = await AChoreIn(household);
        var pause = ChoreBoardProjection.Pauses[household] = new ChoreBoardProjection.Pause();

        var finishingTheFirst = Send(new FinishChores(first));
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var finishingTheSecond = Send(new FinishChores(second));
        // Longer than the two seconds a commit waits for a key: the first attempt of the second command gives up.
        await Task.Delay(TimeSpan.FromSeconds(2.6));
        pause.Released.SetResult();

        (await finishingTheFirst).IsSuccess.Should().BeTrue();
        (await finishingTheSecond).IsSuccess.Should().BeTrue("a wait that ran out is a lost race, and the command is repeated");
        System.Diagnostics.Stopwatch.GetElapsedTime(started).Should().BeGreaterThan(TimeSpan.FromSeconds(2));
        FinishChoresHandler.Attempts[second].Should().BeGreaterThan(1, "the attempt that waited two seconds was rolled back and repeated");
        (await Board(household)).Should().Be((2, 2));
    }
}
