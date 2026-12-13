using System.Data;
using System.Globalization;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests;

/// <summary>
/// ADR-045: a read model is refreshed once per commit, in the transaction of the command. A handler asks for the
/// refresh of a key (<see cref="IReadModels"/>); after the last round of domain events the dispatcher runs every
/// requested <see cref="IReadModelProjection{TKey}"/> once with all its keys, and the unit of work saves what they
/// wrote. A refusal or an exception of a projection refuses the whole command; a repeated attempt starts with no
/// requests.
/// </summary>
public class ReadModelProjectionTests
{
    // ── A tiny domain: a node raises "the board changed" as many times as the command says ──

    private sealed class Node : AggregateRoot<Guid>
    {
        public Node() : base(Guid.NewGuid()) { }

        public void Raise(IDomainEvent domainEvent) => AddDomainEvent(domainEvent);
    }

    /// <summary><paramref name="Again"/>: its handler raises the same change once more, for the next round.</summary>
    private sealed record BoardChanged(int Board, bool Again = false) : DomainEvent;

    private sealed record Refused() : Error("tests.read-model.refused", "The projection refused.");

    /// <summary>What a test tells the handlers and the projections to do, and what they did.</summary>
    private sealed class Script
    {
        public Node Root { get; } = new();

        public string Projection { get; set; } = "ok";

        public bool WithLock { get; set; } = true;

        /// <summary>The unit of work asks for a refresh after the read models of its commit were refreshed.</summary>
        public bool AskAfterTheRefresh { get; set; }

        public List<string> LockNames { get; } = [];

        public Queue<Exception> HandlerFailures { get; } = new();

        public List<string> Trail { get; } = [];
    }

    private sealed class RefreshTheBoard(Script script, IReadModels readModels) : IDomainEventHandler<BoardChanged>
    {
        public Task<AppResult> HandleAsync(BoardChanged changed, CancellationToken ct)
        {
            script.Trail.Add("handler");
            // The counter first: the projections still run in the order of their names.
            readModels.Refresh<CounterProjection, string>("boards");
            readModels.Refresh<BoardProjection, int>(changed.Board);
            if (changed.Again)
                script.Root.Raise(new BoardChanged(changed.Board));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class BoardProjection(Script script, IReadModels readModels, ICqrsDispatcher dispatcher) : IReadModelProjection<int>
    {
        public async Task<AppResult> RefreshAsync(IReadOnlyCollection<int> boards, CancellationToken ct)
        {
            script.Trail.Add($"boards {string.Join(",", boards.Order())}");
            switch (script.Projection)
            {
                case "refuse":
                    return new Refused();
                case "throw":
                    throw new InvalidOperationException("The projection broke.");
                case "raise":
                    script.Root.Raise(new BoardChanged(99));
                    break;
                case "request":
                    readModels.Refresh<CounterProjection, string>("more");
                    break;
                case "nested":
                    return await dispatcher.SendAsync(new Noop(), ct);
            }

            return AppResult.Ok;
        }
    }

    private sealed class CounterProjection(Script script) : IReadModelProjection<string>
    {
        public Task<AppResult> RefreshAsync(IReadOnlyCollection<string> counters, CancellationToken ct)
        {
            script.Trail.Add($"counters {string.Join(",", counters.Order(StringComparer.Ordinal))}");
            return Task.FromResult(AppResult.Ok);
        }
    }

    /// <summary>Nobody registered it.</summary>
    private sealed class ForgottenProjection : IReadModelProjection<int>
    {
        public Task<AppResult> RefreshAsync(IReadOnlyCollection<int> keys, CancellationToken ct) => Task.FromResult(AppResult.Ok);
    }

    // ── Commands ──

    private sealed record Noop : ICommand;

    private sealed class NoopHandler : ICommandHandler<Noop>
    {
        public Task<AppResult> HandleAsync(Noop command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
    }

    /// <summary>Raises a change of every board in <paramref name="Boards"/>, in that order.</summary>
    private sealed record Change(params int[] Boards) : ICommand;

    private sealed class ChangeHandler(Script script) : ICommandHandler<Change>
    {
        public Task<AppResult> HandleAsync(Change command, CancellationToken ct = default)
        {
            foreach (var board in command.Boards)
                script.Root.Raise(new BoardChanged(board));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record ChangeTwice(int Board) : ICommand;

    private sealed class ChangeTwiceHandler(Script script) : ICommandHandler<ChangeTwice>
    {
        public Task<AppResult> HandleAsync(ChangeTwice command, CancellationToken ct = default)
        {
            script.Root.Raise(new BoardChanged(command.Board, Again: true));
            return Task.FromResult(AppResult.Ok);
        }
    }

    /// <summary>The handler asks for the refresh itself, then fails as the script says.</summary>
    private sealed record Touch(int Board) : ICommand;

    private sealed class TouchHandler(Script script, IReadModels readModels) : ICommandHandler<Touch>
    {
        public Task<AppResult> HandleAsync(Touch command, CancellationToken ct = default)
        {
            // Each attempt touches the next board: 1, then 2…
            var board = command.Board + script.Trail.Count(step => step == "touch");
            script.Trail.Add("touch");
            readModels.Refresh<BoardProjection, int>(board);
            if (script.HandlerFailures.TryDequeue(out var failure))
                throw failure;
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record Forget : ICommand;

    private sealed class ForgetHandler(IReadModels readModels) : ICommandHandler<Forget>
    {
        public Task<AppResult> HandleAsync(Forget command, CancellationToken ct = default)
        {
            readModels.Refresh<ForgottenProjection, int>(1);
            return Task.FromResult(AppResult.Ok);
        }
    }

    // ── A unit of work that does what a real one does at commit ──

    /// <summary>A key that holds a date: its text depends on the culture unless Koto takes care.</summary>
    private sealed record Day(DateTime Date);

    private sealed class DayProjection : IReadModelProjection<Day>
    {
        public Task<AppResult> RefreshAsync(IReadOnlyCollection<Day> days, CancellationToken ct) => Task.FromResult(AppResult.Ok);
    }

    private sealed record TouchTheDay(DateTime Date) : ICommand;

    private sealed class TouchTheDayHandler(IReadModels readModels) : ICommandHandler<TouchTheDay>
    {
        public Task<AppResult> HandleAsync(TouchTheDay command, CancellationToken ct = default)
        {
            readModels.Refresh<DayProjection, Day>(new Day(command.Date));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class EventsUnitOfWork(DomainEventDispatcher domainEvents, Script script, IReadModels readModels) : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default)
        {
            script.Trail.Add("begin");
            return Task.CompletedTask;
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            if (script.WithLock)
                await domainEvents.DispatchAsync(SaveAndTakeRaised, Lock, ct);
            else
                await domainEvents.DispatchAsync(SaveAndTakeRaised, ct);
            if (script.AskAfterTheRefresh)
                readModels.Refresh<BoardProjection, int>(5);
            script.Trail.Add("commit");
        }

        public Task RollbackAsync(CancellationToken ct = default)
        {
            script.Trail.Add("rollback");
            return Task.CompletedTask;
        }

        private Task Lock(IReadOnlyList<string> keys, CancellationToken ct)
        {
            script.LockNames.AddRange(keys);
            script.Trail.Add($"lock {string.Join(" ", keys.Select(key => key[(key.LastIndexOf('+') + 1)..]))}");
            return Task.CompletedTask;
        }

        private Task<IReadOnlyList<IDomainEvent>> SaveAndTakeRaised(CancellationToken ct)
        {
            script.Trail.Add("save");
            IReadOnlyList<IDomainEvent> raised = [.. script.Root.DomainEvents];
            script.Root.ClearDomainEvents();
            return Task.FromResult(raised);
        }
    }

    private static (IServiceProvider Services, Script Script) Build()
    {
        var script = new Script();
        var services = new ServiceCollection()
            .AddSingleton(script)
            .AddScoped<IUnitOfWork, EventsUnitOfWork>()
            .AddKotoApplication(o =>
            {
                o.AddTransactionBehavior();
                o.ValidateHandlers = false; // the test assembly holds deliberately broken commands
            });
        services.AddTransient<IDomainEventHandler<BoardChanged>, RefreshTheBoard>();
        services.AddTransient<BoardProjection>();
        services.AddTransient<CounterProjection>();
        services.AddTransient<ICommandHandler<Noop>, NoopHandler>();
        services.AddTransient<ICommandHandler<Change>, ChangeHandler>();
        services.AddTransient<ICommandHandler<ChangeTwice>, ChangeTwiceHandler>();
        services.AddTransient<ICommandHandler<Touch>, TouchHandler>();
        services.AddTransient<ICommandHandler<Forget>, ForgetHandler>();
        services.AddTransient<DayProjection>();
        services.AddTransient<ICommandHandler<TouchTheDay>, TouchTheDayHandler>();
        return (services.BuildServiceProvider(), script);
    }

    private static async Task<AppResult> Send(IServiceProvider services, ICommand command)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    // ── Once per commit ──

    [Fact]
    public async Task A_key_asked_for_by_several_events_is_refreshed_once()
    {
        var (services, script) = Build();

        var result = await Send(services, new Change(1, 1, 1));

        result.IsSuccess.Should().BeTrue();
        script.Trail.Where(step => step.StartsWith("boards", StringComparison.Ordinal)).Should().Equal("boards 1");
        script.Trail.Count(step => step == "handler").Should().Be(3);
    }

    [Fact]
    public async Task A_projection_gets_all_the_keys_of_the_commit_in_one_call()
    {
        var (services, script) = Build();

        (await Send(services, new Change(2, 1, 2))).IsSuccess.Should().BeTrue();

        script.Trail.Where(step => step.StartsWith("boards", StringComparison.Ordinal)).Should().Equal("boards 1,2");
    }

    [Fact]
    public async Task The_projections_run_after_the_last_round_of_events_in_the_order_of_their_names_and_their_writes_are_saved()
    {
        var (services, script) = Build();

        var result = await Send(services, new ChangeTwice(1));

        result.IsSuccess.Should().BeTrue();
        script.Trail.Should().Equal(
            "begin",
            "save", "handler",            // the first round: the event of the command
            "save", "handler",            // the second: the event its handler raised
            "save",                       // nothing new: the rounds are over
            "lock BoardProjection/1 CounterProjection/boards",
            "boards 1", "counters boards",
            "save",                       // what the projections wrote
            "commit");
    }

    [Fact]
    public async Task A_commit_without_requests_runs_no_projection_and_takes_no_lock()
    {
        var (services, script) = Build();

        (await Send(services, new Noop())).IsSuccess.Should().BeTrue();

        script.Trail.Should().Equal("begin", "save", "commit");
    }

    [Fact]
    public async Task A_unit_of_work_without_a_lock_refreshes_all_the_same()
    {
        var (services, script) = Build();
        script.WithLock = false;

        (await Send(services, new Change(1))).IsSuccess.Should().BeTrue();

        script.Trail.Should().Equal("begin", "save", "handler", "save", "boards 1", "counters boards", "save", "commit");
    }

    // ── A projection refuses, breaks or oversteps ──

    [Fact]
    public async Task A_refusal_of_a_projection_answers_the_command_with_its_errors_and_rolls_it_back()
    {
        var (services, script) = Build();
        script.Projection = "refuse";

        var result = await Send(services, new Change(1));

        result.IsFailure.Should().BeTrue();
        result.Errors.Select(e => e.Code).Should().Equal("tests.read-model.refused");
        script.Trail.Should().EndWith("rollback").And.NotContain("commit");
    }

    [Fact]
    public async Task A_refusal_reaches_a_direct_commit_as_an_exception_that_names_the_projection()
    {
        var (services, script) = Build();
        script.Projection = "refuse";
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IReadModels>().Refresh<BoardProjection, int>(1);

        var act = () => scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        var refused = (await act.Should().ThrowAsync<ReadModelRefusedException>()).Which;
        refused.Projection.Should().Be(typeof(BoardProjection));
        refused.Errors.Select(e => e.Code).Should().Equal("tests.read-model.refused");
    }

    [Fact]
    public async Task An_exception_of_a_projection_reaches_the_caller_after_the_rollback()
    {
        var (services, script) = Build();
        script.Projection = "throw";

        var act = () => Send(services, new Change(1));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("The projection broke.");
        script.Trail.Should().EndWith("rollback").And.NotContain("commit");
    }

    [Fact]
    public async Task A_projection_that_changes_an_aggregate_stops_the_commit()
    {
        var (services, script) = Build();
        script.Projection = "raise";

        var act = () => Send(services, new Change(1));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*{nameof(BoardChanged)}*")
            .WithMessage($"*{nameof(BoardProjection)}*")
            .WithMessage("*does not change aggregates*");
        script.Trail.Should().EndWith("rollback").And.NotContain("commit");
    }

    [Fact]
    public async Task A_projection_that_asks_for_a_refresh_is_refused()
    {
        var (services, script) = Build();
        script.Projection = "request";

        var act = () => Send(services, new Change(1));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*{nameof(CounterProjection)}*")
            .WithMessage("*while the read models of this commit are being refreshed*");
        script.Trail.Should().EndWith("rollback");
    }

    [Fact]
    public async Task A_command_sent_from_a_projection_is_refused()
    {
        var (services, script) = Build();
        script.Projection = "nested";

        var act = () => Send(services, new Change(1));

        (await act.Should().ThrowAsync<NestedCommandException>()).Which.Sender.Should().Contain(nameof(BoardProjection));
        script.Trail.Should().EndWith("rollback");
    }

    // ── What an attempt asked for dies with it ──

    [Fact]
    public async Task A_repeated_attempt_starts_with_no_requests()
    {
        var (services, script) = Build();
        script.HandlerFailures.Enqueue(new DBConcurrencyException("Another command was first."));

        var result = await Send(services, new Touch(1));

        result.IsSuccess.Should().BeTrue();
        // The first attempt asked for board 1 and lost the race; the second asked for board 2.
        script.Trail.Where(step => step.StartsWith("boards", StringComparison.Ordinal)).Should().Equal("boards 2");
    }

    [Fact]
    public async Task A_failed_commit_leaves_nothing_for_the_next_commit_of_the_scope()
    {
        var (services, script) = Build();
        using var scope = services.CreateScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        scope.ServiceProvider.GetRequiredService<IReadModels>().Refresh<BoardProjection, int>(1);
        script.Projection = "throw";
        await ((Func<Task>)(() => unitOfWork.CommitAsync())).Should().ThrowAsync<InvalidOperationException>();
        script.Projection = "ok";

        await unitOfWork.CommitAsync();

        script.Trail.Count(step => step == "boards 1").Should().Be(1);
    }

    [Fact]
    public async Task A_refresh_asked_for_outside_a_command_runs_with_the_next_commit_of_the_scope()
    {
        var (services, script) = Build();
        using var scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IReadModels>().Refresh<BoardProjection, int>(7);

        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();

        script.Trail.Should().Contain("boards 7");
    }

    // ── A request that no commit would run ──

    [Fact]
    public async Task A_refresh_asked_for_in_a_command_that_has_no_transaction_is_refused()
    {
        var script = new Script();
        var services = new ServiceCollection()
            .AddSingleton(script)
            .AddKotoApplication(o => o.ValidateHandlers = false);   // no transaction behavior: nothing commits
        services.AddTransient<BoardProjection>();
        services.AddTransient<ICommandHandler<Touch>, TouchHandler>();

        var act = () => Send(services.BuildServiceProvider(), new Touch(1));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*{nameof(BoardProjection)} was asked to refresh 1 in the pipeline of {nameof(Touch)}*")
            .WithMessage("*no commit would run it*");
    }

    [Fact]
    public async Task A_refresh_asked_for_after_the_read_models_of_the_commit_were_refreshed_is_refused()
    {
        var (services, script) = Build();
        script.AskAfterTheRefresh = true;

        var act = () => Send(services, new Change(1));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*after the read models of this commit were refreshed*");
        script.Trail.Should().EndWith("rollback");
    }

    // ── The names a unit of work locks ──

    [Fact]
    public async Task The_name_of_a_key_is_the_same_whatever_the_culture_of_the_request()
    {
        var (services, script) = Build();
        var day = new DateTime(2026, 12, 13);
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            (await Send(services, new TouchTheDay(day))).IsSuccess.Should().BeTrue();
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            (await Send(services, new TouchTheDay(day))).IsSuccess.Should().BeTrue();
            CultureInfo.CurrentCulture.Name.Should().Be("en-US", "the culture of the request is put back");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }

        script.LockNames.Should().HaveCount(2);
        script.LockNames[1].Should().Be(script.LockNames[0]);
        script.LockNames[0].Should().StartWith(typeof(DayProjection).FullName + "/").And.Contain("12/13/2026");
    }

    // ── Wiring ──

    [Fact]
    public async Task A_projection_nobody_registered_is_refused_where_it_is_asked_for()
    {
        var (services, script) = Build();

        var act = () => Send(services, new Forget());

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*{nameof(ForgottenProjection)} is not registered*")
            .WithMessage("*AddKotoApplication*");
        script.Trail.Should().EndWith("rollback");
    }
}
