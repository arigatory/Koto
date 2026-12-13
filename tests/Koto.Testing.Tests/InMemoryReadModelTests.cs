using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// ADR-045 over storage in memory: the read models a command asked for are refreshed once inside its commit, a row
/// written through <see cref="InMemoryReadModel{TKey,TModel}"/> lands with the commit and is dropped by a rollback, and
/// two commands that refresh one key at the same time wait for each other, as on a database.
/// </summary>
public class InMemoryReadModelTests
{
    // ── Chores of a household, and a board per household kept ready for reading ──

    private sealed record ChoreAdded(Guid Household) : DomainEvent;

    private sealed record ChoreDone(Guid Household) : DomainEvent;

    private sealed record BoardIsFrozen(Guid Household) : Error("chores.board.frozen", "This board takes no changes.");

    private sealed class Chore : AggregateRoot<Guid>
    {
        private Chore(Guid id, Guid household) : base(id) => Household = household;

        public Guid Household { get; }

        public bool Done { get; private set; }

        public static Chore In(Guid id, Guid household)
        {
            var chore = new Chore(id, household);
            chore.AddDomainEvent(new ChoreAdded(household));
            return chore;
        }

        public void Finish()
        {
            Done = true;
            AddDomainEvent(new ChoreDone(Household));
        }
    }

    private sealed record Board(Guid Household, int Chores, int Done);

    private interface IChores : IRepository<Chore, Guid>
    {
        IReadOnlyList<Chore> Of(Guid household);
    }

    private sealed class InMemoryChores(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Chore, Guid>(unitOfWork), IChores
    {
        public IReadOnlyList<Chore> Of(Guid household) => [.. Where(chore => chore.Household == household)];
    }

    private sealed class Boards(InMemoryUnitOfWork unitOfWork) : InMemoryReadModel<Guid, Board>(unitOfWork);

    /// <summary>What a test tells the projection to do, and what it did.</summary>
    private sealed class Script
    {
        public int Runs;

        public bool Frozen { get; set; }

        public TaskCompletionSource? Reached { get; set; }

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class RefreshTheBoard(IReadModels readModels) : IDomainEventHandler<ChoreAdded>, IDomainEventHandler<ChoreDone>
    {
        public Task<AppResult> HandleAsync(ChoreAdded added, CancellationToken ct)
        {
            readModels.Refresh<BoardProjection, Guid>(added.Household);
            return Task.FromResult(AppResult.Ok);
        }

        public Task<AppResult> HandleAsync(ChoreDone done, CancellationToken ct)
        {
            readModels.Refresh<BoardProjection, Guid>(done.Household);
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class BoardProjection(IChores chores, Boards boards, Script script) : IReadModelProjection<Guid>
    {
        public async Task<AppResult> RefreshAsync(IReadOnlyCollection<Guid> households, CancellationToken ct)
        {
            Interlocked.Increment(ref script.Runs);
            foreach (var household in households)
            {
                if (script.Frozen)
                    return new BoardIsFrozen(household);

                var all = chores.Of(household);
                // The first refresh stops between its read and its write until the test lets it go.
                if (Interlocked.Exchange(ref _pause, null) is { } reached)
                {
                    reached.SetResult();
                    await script.Released.Task;
                }

                boards.Save(household, new Board(household, all.Count, all.Count(chore => chore.Done)));
            }

            return AppResult.Ok;
        }

        private TaskCompletionSource? _pause = script.Reached is { Task.IsCompleted: false } reached ? reached : null;
    }

    private sealed record AddChore(Guid Chore, Guid Household) : ICommand;

    private sealed class AddChoreHandler(IChores chores) : ICommandHandler<AddChore>
    {
        public Task<AppResult> HandleAsync(AddChore command, CancellationToken ct = default)
        {
            chores.Add(Chore.In(command.Chore, command.Household));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record FinishChores(params Guid[] Chores) : ICommand;

    private sealed class FinishChoresHandler(IChores chores) : ICommandHandler<FinishChores>
    {
        public async Task<AppResult> HandleAsync(FinishChores command, CancellationToken ct = default)
        {
            foreach (var id in command.Chores)
                (await chores.GetByIdAsync(id, ct))!.Finish();
            return AppResult.Ok;
        }
    }

    private static (ServiceProvider Services, Script Script) Build()
    {
        var script = new Script();
        var services = new ServiceCollection();
        services.AddSingleton(script);
        services.AddKotoInMemoryPersistence();
        services.AddScoped<IChores, InMemoryChores>();
        services.AddScoped<Boards>();
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<AddChore>, AddChoreHandler>();
        services.AddTransient<ICommandHandler<FinishChores>, FinishChoresHandler>();
        services.AddTransient<IDomainEventHandler<ChoreAdded>, RefreshTheBoard>();
        services.AddTransient<IDomainEventHandler<ChoreDone>, RefreshTheBoard>();
        services.AddTransient<BoardProjection>();
        return (services.BuildServiceProvider(validateScopes: true), script);
    }

    private static async Task<AppResult> Send(IServiceProvider services, ICommand command)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    private static async Task<Guid> AChoreIn(IServiceProvider services, Guid household)
    {
        var chore = Guid.NewGuid();
        (await Send(services, new AddChore(chore, household))).IsSuccess.Should().BeTrue();
        return chore;
    }

    private static Board? BoardOf(IServiceProvider services, Guid household)
    {
        using var scope = services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<Boards>().Find(household);
    }

    // ── The store of a read model ──

    [Fact]
    public async Task A_row_lands_with_the_commit_and_until_then_only_its_unit_of_work_sees_it()
    {
        var store = new InMemoryStore();
        var writing = new InMemoryUnitOfWork(store);
        var household = Guid.NewGuid();
        var board = new Board(household, 2, 1);

        new Boards(writing).Save(household, board);

        new Boards(writing).Find(household).Should().Be(board);
        new Boards(new InMemoryUnitOfWork(store)).Find(household).Should().BeNull("the row is not committed yet");

        await writing.CommitAsync();

        new Boards(new InMemoryUnitOfWork(store)).Find(household).Should().Be(board).And.NotBeSameAs(board, "a reader gets its own copy");
    }

    [Fact]
    public async Task A_rollback_drops_the_row()
    {
        var store = new InMemoryStore();
        var writing = new InMemoryUnitOfWork(store);
        var household = Guid.NewGuid();
        new Boards(writing).Save(household, new Board(household, 1, 0));

        await writing.RollbackAsync();
        await writing.CommitAsync();

        new Boards(new InMemoryUnitOfWork(store)).Find(household).Should().BeNull();
    }

    [Fact]
    public async Task A_row_is_replaced_removed_and_found_by_what_it_holds()
    {
        var store = new InMemoryStore();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var writing = new InMemoryUnitOfWork(store);
        new Boards(writing).Save(first, new Board(first, 1, 0));
        new Boards(writing).Save(second, new Board(second, 5, 5));
        await writing.CommitAsync();

        var changing = new InMemoryUnitOfWork(store);
        new Boards(changing).Save(first, new Board(first, 2, 1));
        new Boards(changing).Remove(second);

        new Boards(changing).Where(board => board.Chores > 0).Should().Equal(new Board(first, 2, 1));
        new Boards(new InMemoryUnitOfWork(store)).Where(board => board.Chores > 0).Should().HaveCount(2, "nothing is committed yet");

        await changing.CommitAsync();

        var reading = new Boards(new InMemoryUnitOfWork(store));
        reading.Find(first).Should().Be(new Board(first, 2, 1));
        reading.Find(second).Should().BeNull();
    }

    // ── The refresh inside the commit ──

    [Fact]
    public async Task The_read_model_is_refreshed_in_the_commit_of_the_command_once_for_several_events()
    {
        var (services, script) = Build();
        var household = Guid.NewGuid();
        var chores = new[] { await AChoreIn(services, household), await AChoreIn(services, household), await AChoreIn(services, household) };
        var before = script.Runs;

        var result = await Send(services, new FinishChores(chores[0], chores[1]));

        result.IsSuccess.Should().BeTrue();
        (script.Runs - before).Should().Be(1, "two chores done raise two events about one board");
        BoardOf(services, household).Should().Be(new Board(household, 3, 2));
    }

    [Fact]
    public async Task A_refusal_of_the_projection_rolls_the_command_back_and_answers_it()
    {
        var (services, script) = Build();
        var household = Guid.NewGuid();
        await AChoreIn(services, household);
        script.Frozen = true;
        var refused = Guid.NewGuid();

        var result = await Send(services, new AddChore(refused, household));

        result.FirstError.Code.Should().Be("chores.board.frozen");
        BoardOf(services, household).Should().Be(new Board(household, 1, 0));
        using var scope = services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IChores>().GetByIdAsync(refused)).Should().BeNull("the chore is rolled back with the refusal");
    }

    [Fact]
    public async Task Two_commands_that_refresh_one_key_at_the_same_time_leave_a_row_that_shows_both()
    {
        var (services, script) = Build();
        var household = Guid.NewGuid();
        var first = await AChoreIn(services, household);
        var second = await AChoreIn(services, household);
        var runsBefore = script.Runs;
        script.Reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The first command has read the chores (its own is done, the other is not) and stops before it writes.
        var finishingTheFirst = Send(services, new FinishChores(first));
        await script.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The second waits for the key: its projection does not start.
        var finishingTheSecond = Send(services, new FinishChores(second));
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        (script.Runs - runsBefore).Should().Be(1, "the second command waits for the key of the board");

        script.Released.SetResult();
        (await finishingTheFirst).IsSuccess.Should().BeTrue();
        (await finishingTheSecond).IsSuccess.Should().BeTrue();

        BoardOf(services, household).Should().Be(new Board(household, 2, 2));
    }
}
