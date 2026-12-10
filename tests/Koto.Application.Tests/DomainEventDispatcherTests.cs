using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests;

/// <summary>
/// ADR-040: the unit of work hands the domain events of a commit to their handlers in the commit's transaction. A
/// refusal or an exception of a handler refuses the whole command; handlers of one event run in the order of their
/// full names; a chain of events runs round after round and a cycle stops at <see cref="DomainEventDispatcher.MaxRounds"/>;
/// neither a command nor a domain event handler sends a command (<see cref="NestedCommandException"/>).
/// </summary>
public class DomainEventDispatcherTests
{
    // ── A tiny domain: a node raises whatever event the test tells it to ──

    private sealed class Node : AggregateRoot<Guid>
    {
        public Node() : base(Guid.NewGuid()) { }

        public void Raise(IDomainEvent domainEvent) => AddDomainEvent(domainEvent);
    }

    private sealed record Started(Guid Run, Node Next, string Mode) : DomainEvent;

    private sealed record Continued(Guid Run, Node Next, string Mode) : DomainEvent;

    private sealed record Finished(Guid Run) : DomainEvent;

    private sealed record Refused(Guid Run) : Error("tests.handler.refused", "The handler refused.");

    /// <summary>What the handlers did, per run (tests run in parallel).</summary>
    private static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Trail = new();

    private static void Record(Guid run, string step) => Trail.GetOrAdd(run, _ => new()).Enqueue(step);

    private static IReadOnlyList<string> TrailOf(Guid run) => [.. Trail.GetOrAdd(run, _ => new())];

    // Two handlers of Started: they run in the order of their full names (…+AFirstOfStarted, …+BSecondOfStarted).
    private sealed class BSecondOfStarted : IDomainEventHandler<Started>
    {
        public Task<AppResult> HandleAsync(Started started, CancellationToken ct)
        {
            Record(started.Run, "second");
            return started.Mode switch
            {
                "refuse" => Task.FromResult<AppResult>(new Refused(started.Run)),
                "throw" => throw new InvalidOperationException("The handler broke."),
                "cascade" or "cycle" => Continue(started),
                _ => Task.FromResult(AppResult.Ok),
            };
        }

        private static Task<AppResult> Continue(Started started)
        {
            started.Next.Raise(new Continued(started.Run, started.Next, started.Mode));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class AFirstOfStarted(ICqrsDispatcher dispatcher) : IDomainEventHandler<Started>
    {
        public async Task<AppResult> HandleAsync(Started started, CancellationToken ct)
        {
            Record(started.Run, "first");
            if (started.Mode == "nested")
                return await dispatcher.SendAsync(new Noop(), ct);
            return AppResult.Ok;
        }
    }

    private sealed class OnContinued : IDomainEventHandler<Continued>
    {
        public Task<AppResult> HandleAsync(Continued continued, CancellationToken ct)
        {
            Record(continued.Run, "continued");
            continued.Next.Raise(continued.Mode == "cycle"
                ? new Started(continued.Run, continued.Next, "cycle")
                : new Finished(continued.Run));
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed class OnFinished : IDomainEventHandler<Finished>
    {
        public Task<AppResult> HandleAsync(Finished finished, CancellationToken ct)
        {
            Record(finished.Run, "finished");
            return Task.FromResult(AppResult.Ok);
        }
    }

    // ── Commands ──

    private sealed record Noop : ICommand;

    private sealed class NoopHandler : ICommandHandler<Noop>
    {
        public Task<AppResult> HandleAsync(Noop command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
    }

    /// <summary>Raises <see cref="Event"/> on <see cref="Root"/>: the command's change.</summary>
    private sealed record Raise(Node Root, IDomainEvent Event) : ICommand;

    private sealed class RaiseHandler : ICommandHandler<Raise>
    {
        public Task<AppResult> HandleAsync(Raise command, CancellationToken ct = default)
        {
            command.Root.Raise(command.Event);
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record SendFromInside(ICommand Inner) : ICommand;

    private sealed class SendFromInsideHandler(ICqrsDispatcher dispatcher) : ICommandHandler<SendFromInside>
    {
        public Task<AppResult> HandleAsync(SendFromInside command, CancellationToken ct = default) =>
            dispatcher.SendAsync(command.Inner, ct);
    }

    private sealed record SendFromInsideByHand(ICommand Inner) : ICommand, INonTransactionalCommand;

    private sealed class SendFromInsideByHandHandler(ICqrsDispatcher dispatcher) : ICommandHandler<SendFromInsideByHand>
    {
        public Task<AppResult> HandleAsync(SendFromInsideByHand command, CancellationToken ct = default) =>
            dispatcher.SendAsync(command.Inner, ct);
    }

    // ── A unit of work that does what a real one does at commit: hand the raised events to their handlers ──

    private sealed class Tracked
    {
        public List<Node> Nodes { get; } = [];

        public List<string> Calls { get; } = [];
    }

    private sealed class EventsUnitOfWork(DomainEventDispatcher domainEvents, Tracked tracked) : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default)
        {
            tracked.Calls.Add("begin");
            return Task.CompletedTask;
        }

        public async Task CommitAsync(CancellationToken ct = default)
        {
            await domainEvents.DispatchAsync(_ => Task.FromResult(TakeRaised()), ct);
            tracked.Calls.Add("commit");
        }

        public Task RollbackAsync(CancellationToken ct = default)
        {
            tracked.Calls.Add("rollback");
            return Task.CompletedTask;
        }

        private IReadOnlyList<IDomainEvent> TakeRaised()
        {
            var raised = tracked.Nodes.SelectMany(n => n.DomainEvents).ToList();
            foreach (var node in tracked.Nodes)
                node.ClearDomainEvents();
            return raised;
        }
    }

    private static (IServiceProvider Services, Tracked Tracked, Node Root) Build()
    {
        var tracked = new Tracked();
        var root = new Node();
        tracked.Nodes.Add(root);
        var services = new ServiceCollection()
            .AddSingleton(tracked)
            .AddScoped<IUnitOfWork, EventsUnitOfWork>()
            .AddKotoApplication(o =>
            {
                o.AddTransactionBehavior();
                o.ValidateHandlers = false; // the test assembly holds deliberately broken commands
            });
        // Registered by hand in name order, as AddKotoApplication registers what it scans.
        services.AddTransient<IDomainEventHandler<Started>, AFirstOfStarted>();
        services.AddTransient<IDomainEventHandler<Started>, BSecondOfStarted>();
        services.AddTransient<IDomainEventHandler<Continued>, OnContinued>();
        services.AddTransient<IDomainEventHandler<Finished>, OnFinished>();
        services.AddTransient<ICommandHandler<Noop>, NoopHandler>();
        services.AddTransient<ICommandHandler<Raise>, RaiseHandler>();
        services.AddTransient<ICommandHandler<SendFromInside>, SendFromInsideHandler>();
        services.AddTransient<ICommandHandler<SendFromInsideByHand>, SendFromInsideByHandHandler>();
        return (services.BuildServiceProvider(), tracked, root);
    }

    private static async Task<AppResult> Send(IServiceProvider services, ICommand command)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    [Fact]
    public async Task The_handlers_of_one_event_run_in_the_order_of_their_full_names()
    {
        var (services, tracked, root) = Build();
        var run = Guid.NewGuid();

        var result = await Send(services, new Raise(root, new Started(run, root, "ok")));

        result.IsSuccess.Should().BeTrue();
        TrailOf(run).Should().Equal("first", "second");
        tracked.Calls.Should().Equal("begin", "commit");
    }

    [Fact]
    public async Task A_refusal_of_a_handler_answers_the_command_with_its_errors_and_rolls_it_back()
    {
        var (services, tracked, root) = Build();
        var run = Guid.NewGuid();

        var result = await Send(services, new Raise(root, new Started(run, root, "refuse")));

        result.IsFailure.Should().BeTrue();
        result.Errors.Select(e => e.Code).Should().Equal("tests.handler.refused");
        tracked.Calls.Should().Equal("begin", "rollback");
    }

    [Fact]
    public async Task An_exception_of_a_handler_reaches_the_caller_after_the_rollback()
    {
        var (services, tracked, root) = Build();
        var run = Guid.NewGuid();

        var act = () => Send(services, new Raise(root, new Started(run, root, "throw")));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("The handler broke.");
        tracked.Calls.Should().Equal("begin", "rollback");
    }

    [Fact]
    public async Task A_cascade_of_events_runs_round_after_round_in_one_commit()
    {
        var (services, tracked, root) = Build();
        var run = Guid.NewGuid();

        var result = await Send(services, new Raise(root, new Started(run, root, "cascade")));

        result.IsSuccess.Should().BeTrue();
        TrailOf(run).Should().Equal("first", "second", "continued", "finished");
        tracked.Calls.Should().Equal("begin", "commit");
    }

    [Fact]
    public async Task A_cycle_stops_at_the_round_limit_and_names_the_chain()
    {
        var (services, tracked, root) = Build();
        var run = Guid.NewGuid();

        var act = () => Send(services, new Raise(root, new Started(run, root, "cycle")));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage($"*{DomainEventDispatcher.MaxRounds} rounds*")
            .WithMessage("*Started → Continued → Started → Continued*");
        tracked.Calls.Should().Equal("begin", "rollback");
    }

    // ── A command never sends a command ──

    [Fact]
    public async Task A_command_sent_from_inside_a_command_is_refused()
    {
        var (services, tracked, _) = Build();

        var act = () => Send(services, new SendFromInside(new Noop()));

        var thrown = (await act.Should().ThrowAsync<NestedCommandException>()).Which;
        thrown.Command.Should().Be(typeof(Noop));
        thrown.Sender.Should().Be(nameof(SendFromInside));
        thrown.Message.Should().Contain("domain events").And.Contain("each in its own transaction");
        tracked.Calls.Should().Equal("begin", "rollback");
    }

    [Fact]
    public async Task A_command_sent_from_inside_a_non_transactional_command_is_refused_too()
    {
        var (services, _, _) = Build();

        var act = () => Send(services, new SendFromInsideByHand(new Noop()));

        (await act.Should().ThrowAsync<NestedCommandException>()).Which.Sender.Should().Be(nameof(SendFromInsideByHand));
    }

    [Fact]
    public async Task A_command_sent_from_a_domain_event_handler_is_refused()
    {
        var (services, tracked, root) = Build();
        var run = Guid.NewGuid();

        var act = () => Send(services, new Raise(root, new Started(run, root, "nested")));

        (await act.Should().ThrowAsync<NestedCommandException>()).Which.Sender
            .Should().Contain(nameof(AFirstOfStarted)).And.Contain(nameof(Started));
        tracked.Calls.Should().Equal("begin", "rollback");
    }

    [Fact]
    public async Task Commands_sent_one_after_another_by_the_caller_each_run()
    {
        var (services, tracked, _) = Build();

        (await Send(services, new Noop())).IsSuccess.Should().BeTrue();
        (await Send(services, new Noop())).IsSuccess.Should().BeTrue();

        tracked.Calls.Should().Equal("begin", "commit", "begin", "commit");
    }
}
