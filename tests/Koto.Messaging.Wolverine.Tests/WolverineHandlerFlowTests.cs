using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Tests;

/// <summary>What storage does before it saves: asks the sensor, and records the answer under a label.</summary>
public static class Storage
{
    private static readonly ConcurrentDictionary<string, string> Answers = new();

    public const string Saved = "saved";

    public static void Save(string label)
    {
        try
        {
            WolverineHandlerFlow.EnsureACommandWrites(typeof(Storage));
            Answers[label] = Saved;
        }
        catch (InvalidOperationException refusal)
        {
            Answers[label] = refusal.Message;
        }
    }

    public static string Of(string label) => Answers.GetValueOrDefault(label) ?? "nothing was saved under " + label;
}

public sealed record SaveNow(string Label);

public static class SavesSynchronously
{
    public static void Handle(SaveNow message) => Storage.Save(message.Label);
}

/// <summary>What a handler does with runs of its own before it saves.</summary>
public enum Leaving
{
    /// <summary>Leaves its run twice.</summary>
    Twice,

    /// <summary>Enters two runs and leaves the outer one first (the recheck of round 5, В1).</summary>
    OutOfOrder,

    /// <summary>Leaves its run in a method it awaits: the flow of the handler keeps the run that is over.</summary>
    InAnAwaitedMethod,

    /// <summary>After that, enters one more run and leaves it.</summary>
    AndOneMoreAfterThat,
}

public sealed record SaveAfterLeaving(string Label, Leaving Leaving);

/// <summary>Tries to switch the sensor off with the only runs it can get, the ones it enters itself.</summary>
public static class LeavesThenSaves
{
    public static async Task Handle(SaveAfterLeaving message)
    {
        var own = WolverineHandlerFlow.Enter(typeof(SaveAfterLeaving));
        switch (message.Leaving)
        {
            case Leaving.Twice:
                WolverineHandlerFlow.Leave(own);
                WolverineHandlerFlow.Leave(own);
                break;
            case Leaving.OutOfOrder:
                var inner = WolverineHandlerFlow.Enter(typeof(SaveAfterLeaving));
                WolverineHandlerFlow.Leave(own);
                WolverineHandlerFlow.Leave(inner);
                break;
            case Leaving.InAnAwaitedMethod:
                await LeaveElsewhereAsync(own);
                break;
            case Leaving.AndOneMoreAfterThat:
                await LeaveElsewhereAsync(own);
                WolverineHandlerFlow.Leave(WolverineHandlerFlow.Enter(typeof(SaveAfterLeaving)));
                break;
        }

        Storage.Save(message.Label);
    }

    // What an awaited method does to the flow does not come back: the handler keeps the run, which is over now.
    private static async Task LeaveElsewhereAsync(WolverineHandlerFlow.Run run)
    {
        await Task.Yield();
        WolverineHandlerFlow.Leave(run);
    }
}

public sealed record Poll(string Label, int Of, int Left, int Overlap);

/// <summary>
/// A poller written by hand (the second recheck of round 5): a handler that starts the next message without awaiting
/// it and goes on until <see cref="Poll.Overlap"/> more have started. Every handler enters in a flow captured from
/// one that still goes, and that one ends afterwards. Exactly <see cref="Poll.Overlap"/> handlers go when the next
/// one enters, whatever the load: a handler starts the next message once the handler that far behind it is over.
/// </summary>
public static class Polls
{
    private static readonly ConcurrentDictionary<string, Round> Rounds = new();

    public sealed class Round(IHost host)
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _started = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _finished = new();

        public IHost Host { get; } = host;

        /// <summary>The runs the handlers entered themselves and left: a test cannot hold the run of a handler.</summary>
        public ConcurrentQueue<WeakReference> Over { get; } = new();

        /// <summary>How many of <see cref="Over"/> the flow of the last handler still held.</summary>
        public TaskCompletionSource<int> Kept { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started(int left) =>
            _started.GetOrAdd(left, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        /// <summary>Wolverine is done with the message, and so is the flow that started it.</summary>
        public TaskCompletionSource Finished(int left) =>
            _finished.GetOrAdd(left, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    public static Round Begin(string label, IHost host) => Rounds[label] = new Round(host);

    public static async Task Handle(Poll message)
    {
        var round = Rounds[message.Label];
        // A run of its own on top of the handler's: it is kept, or let go, together with the handler's.
        var own = WolverineHandlerFlow.Enter(typeof(Poll));
        round.Started(message.Left).TrySetResult();
        if (message.Left + message.Overlap < message.Of)
            await round.Finished(message.Left + message.Overlap).Task;
        if (message.Left == 0)
        {
            // The handlers that still go wait for this count. What is over and still alive is held by this flow.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            round.Kept.TrySetResult(round.Over.Count(run => run.IsAlive));
            WolverineHandlerFlow.Leave(own);
            return;
        }

        _ = Task.Run(async () =>
        {
            await using (var scope = round.Host.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(message with { Left = message.Left - 1 });
            round.Finished(message.Left - 1).TrySetResult();
        });
        await Task.WhenAny(round.Started(message.Left - message.Overlap).Task, round.Kept.Task);
        WolverineHandlerFlow.Leave(own);
        round.Over.Enqueue(new WeakReference(own));
    }
}

public sealed record SaveLater(string Label);

public static class SavesAfterAnAwait
{
    public static async Task Handle(SaveLater message)
    {
        await Task.Yield();
        Storage.Save(message.Label);
    }
}

public sealed record SaveInBefore(string Label);

/// <summary>Wolverine calls <c>Before</c> and <c>After</c> of the handler class around <c>Handle</c>.</summary>
public static class SavesAroundItsHandler
{
    public static void Before(SaveInBefore message) => Storage.Save(message.Label + ":before");

    public static void Handle(SaveInBefore message)
    {
    }

    public static void After(SaveInBefore message) => Storage.Save(message.Label + ":after");
}

public sealed record SaveWhileBuilt(string Label);

/// <summary>Saves while it is built; registered by type, so Wolverine's code builds it.</summary>
public sealed class BuiltByType
{
    public BuiltByType() => Storage.Save("built-by-type");
}

/// <summary>Saves while it is built; registered with a factory, so the container builds it.</summary>
public sealed class BuiltByAFactory
{
    public BuiltByAFactory() => Storage.Save("built-by-a-factory");
}

/// <summary>Its constructor saves too.</summary>
public sealed class SavesInItsConstructor
{
    public SavesInItsConstructor(BuiltByType byType, BuiltByAFactory byAFactory) => Storage.Save("built-the-handler");

    public void Handle(SaveWhileBuilt message) => Storage.Save(message.Label);
}

public sealed record SaveInMiddleware(string Label);

public static class OnlyRecords
{
    public static void Handle(SaveInMiddleware message)
    {
    }
}

/// <summary>A middleware the service adds to its handlers, before it calls <c>UseKotoInProcessMessaging</c>.</summary>
public static class SavingMiddleware
{
    public static void Before(Envelope envelope)
    {
        if (envelope.Message is SaveInMiddleware message)
            Storage.Save(message.Label);
    }
}

public sealed record SaveTwice(string Label);

public static class FirstOfTwo
{
    public static void Handle(SaveTwice message) => Storage.Save(message.Label + ":first");
}

public static class SecondOfTwo
{
    public static void Handle(SaveTwice message) => Storage.Save(message.Label + ":second");
}

public sealed class Boom() : Exception("The handler failed.");

public sealed record SaveThenFail(string Label);

/// <summary>Synchronous, so nothing but the handler's own code takes the mark out of the flow.</summary>
public static class FailsAfterSaving
{
    public static void Handle(SaveThenFail message)
    {
        Storage.Save(message.Label);
        throw new Boom();
    }
}

public sealed record SaveInTheBackground(string Label, bool ThenFail = false);

/// <summary>Starts work that outlives the handler: it captured the flow of the handler.</summary>
public static class StartsBackgroundWork
{
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> Gates = new();
    public static readonly ConcurrentDictionary<string, Task> Work = new();

    public static void Handle(SaveInTheBackground message)
    {
        var gate = Gates[message.Label];
        var during = new ManualResetEventSlim();
        Work[message.Label] = Task.Run(async () =>
        {
            Storage.Save(message.Label + ":during");
            during.Set();
            await gate.Task;
            Storage.Save(message.Label + ":after");
        });
        // The first save happens while the handler still runs.
        during.Wait(TimeSpan.FromSeconds(10));
        if (message.ThenFail)
            throw new Boom();
    }
}

public sealed record SaveAround(string Label);

public sealed record SaveInside(string Label);

/// <summary>Invokes another handler inline and saves after it returned: the flow is still this handler's.</summary>
public static class InvokesAnotherHandler
{
    public static async Task Handle(SaveAround message, IMessageBus bus)
    {
        await bus.InvokeAsync(new SaveInside(message.Label + ":inner"));
        Storage.Save(message.Label + ":outer");
    }
}

public static class InvokedInline
{
    public static void Handle(SaveInside message) => Storage.Save(message.Label);
}

public enum Then
{
    Nothing,
    InvokeAHandler,
    PublishAMessage,
    ScheduleAMessage,
}

public sealed record Ship(string Label, Then Then = Then.Nothing) : ICommand;

/// <summary>A command with a transaction: it saves, and may hand a message to Wolverine while its transaction is open.</summary>
public sealed class ShipHandler(IMessageBus bus) : ICommandHandler<Ship>
{
    public async Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default)
    {
        Storage.Save(command.Label + ":command");
        switch (command.Then)
        {
            case Then.InvokeAHandler:
                await bus.InvokeAsync(new SaveInside(command.Label + ":invoked"), ct);
                break;
            case Then.PublishAMessage:
                await bus.PublishAsync(new ShipRequested(command.Label + ":published"));
                break;
            case Then.ScheduleAMessage:
                await bus.ScheduleAsync(new ShipRequested(command.Label + ":scheduled"), TimeSpan.FromMilliseconds(50));
                break;
        }

        return Result.Ok;
    }
}

public sealed record ShipRequested(string Label);

public static class SendsACommand
{
    public static async Task Handle(ShipRequested message, ICqrsDispatcher dispatcher, CancellationToken ct)
    {
        Storage.Save(message.Label + ":before");
        _ = await dispatcher.SendAsync(new Ship(message.Label), ct);
        Storage.Save(message.Label + ":after");
    }
}

/// <summary>A unit of work with nothing behind it: the transaction of a command is what the tests need.</summary>
public sealed class NoStorage : IUnitOfWork
{
    public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task CommitAsync(CancellationToken ct = default)
    {
        CommandTransaction.EnsureTheCommandCommits();
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// The mark of the flow of a Wolverine handler (<see cref="WolverineHandlerFlow"/>, review 5 finding 3): where it is
/// set, where a save is allowed inside it, and that nothing of it is left when the handler is over.
/// </summary>
public class WolverineHandlerFlowTests
{
    private const string Refused = "was saved while Wolverine handled";

    private static Task<IHost> StartAsync(Action<WolverineOptions>? before = null, params Type[] handlers) =>
        StartAsync(before, null, handlers);

    private static Task<IHost> StartAsync(
        Action<WolverineOptions>? before, Action<IServiceCollection>? registrations, params Type[] handlers) =>
        Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                before?.Invoke(opts);
                var discovery = opts.Discovery.DisableConventionalDiscovery();
                foreach (var handler in handlers)
                    discovery.IncludeType(handler);
                opts.UseKotoInProcessMessaging();
            })
            .ConfigureServices(services =>
            {
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
                // Only this file's command: the test assembly holds commands of other tests.
                services.AddKotoApplication(o =>
                {
                    o.ValidateHandlers = false;
                    o.AddTransactionBehavior();
                });
                services.AddScoped<IUnitOfWork, NoStorage>();
                services.AddTransient<ICommandHandler<Ship>, ShipHandler>();
                registrations?.Invoke(services);
            })
            .StartAsync();

    private static async Task InvokeAsync(IHost host, object message)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(message);
    }

    private static string Label() => Guid.NewGuid().ToString("N");

    [Fact]
    public async Task A_save_in_a_handler_is_refused_before_and_after_its_first_await()
    {
        using var host = await StartAsync(null, typeof(SavesSynchronously), typeof(SavesAfterAnAwait));
        var now = Label();
        var later = Label();

        await InvokeAsync(host, new SaveNow(now));
        await InvokeAsync(host, new SaveLater(later));

        Storage.Of(now).Should().Contain($"Storage {Refused} SaveNow").And.Contain("ICqrsDispatcher");
        Storage.Of(later).Should().Contain($"Storage {Refused} SaveLater");
        await host.StopAsync();
    }

    [Fact]
    public async Task The_methods_Wolverine_calls_around_the_handler_run_in_its_flow()
    {
        using var host = await StartAsync(null, typeof(SavesAroundItsHandler));
        var label = Label();

        await InvokeAsync(host, new SaveInBefore(label));

        Storage.Of(label + ":before").Should().Contain(Refused);
        Storage.Of(label + ":after").Should().Contain(Refused);
        await host.StopAsync();
    }

    // Where the mark starts: at the first line of the handler's code. The handler class is built inside it; the
    // services the handler takes are built before it, whoever builds them. A constructor or a factory of such a
    // service that saves is not in the flow yet. Pinned here, because the README says so.
    [Fact]
    public async Task The_handler_is_built_inside_the_mark_and_the_services_it_takes_before_it()
    {
        using var host = await StartAsync(
            opts => opts.CodeGeneration.AlwaysUseServiceLocationFor<BuiltByAFactory>(),
            services =>
            {
                services.AddScoped<BuiltByType>();
                services.AddScoped(_ => new BuiltByAFactory());
            },
            typeof(SavesInItsConstructor));
        var label = Label();

        await InvokeAsync(host, new SaveWhileBuilt(label));

        Storage.Of(label).Should().Contain($"{Refused} SaveWhileBuilt");
        Storage.Of("built-the-handler").Should().Contain($"{Refused} SaveWhileBuilt");
        Storage.Of("built-by-type").Should().Be(Storage.Saved, "the sensor does not see a save made while a service is built");
        Storage.Of("built-by-a-factory").Should().Be(Storage.Saved);
        await host.StopAsync();
    }

    [Fact]
    public async Task A_middleware_the_service_added_first_runs_in_the_flow_of_the_handler()
    {
        // Added before UseKotoInProcessMessaging: Wolverine puts the middleware in the order it was added.
        using var host = await StartAsync(opts => opts.Policies.AddMiddleware(typeof(SavingMiddleware)), typeof(OnlyRecords));
        var label = Label();

        await InvokeAsync(host, new SaveInMiddleware(label));

        Storage.Of(label).Should().Contain($"{Refused} SaveInMiddleware");
        await host.StopAsync();
    }

    [Fact]
    public async Task Each_of_two_handlers_of_one_message_is_marked()
    {
        using var host = await StartAsync(
            opts => opts.MultipleHandlerBehavior = MultipleHandlerBehavior.Separated, typeof(FirstOfTwo), typeof(SecondOfTwo));
        var label = Label();

        await host.TrackActivity().Timeout(TimeSpan.FromSeconds(20))
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(new SaveTwice(label)).AsTask()));

        Storage.Of(label + ":first").Should().Contain(Refused);
        Storage.Of(label + ":second").Should().Contain(Refused);
        await host.StopAsync();
    }

    [Fact]
    public async Task The_command_a_handler_sends_saves_and_the_handler_around_it_does_not()
    {
        using var host = await StartAsync(null, typeof(SendsACommand));
        var label = Label();

        await InvokeAsync(host, new ShipRequested(label));

        Storage.Of(label + ":before").Should().Contain(Refused);
        Storage.Of(label + ":command").Should().Be(Storage.Saved, "the transaction of the command is open");
        Storage.Of(label + ":after").Should().Contain(Refused, "the transaction of the command has ended");
        await host.StopAsync();
    }

    // The handler has a scope and a connection of its own: what it saves is not in the transaction of the command
    // that invoked it, although that transaction is open in the flow.
    [Fact]
    public async Task A_handler_invoked_from_inside_a_command_does_not_save()
    {
        using var host = await StartAsync(null, typeof(InvokedInline));
        var label = Label();

        await using (var scope = host.Services.CreateAsyncScope())
            _ = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Ship(label, Then.InvokeAHandler));

        Storage.Of(label + ":command").Should().Be(Storage.Saved);
        Storage.Of(label + ":invoked").Should().Contain(Refused).And.Contain("invoked from inside a command");
        await host.StopAsync();
    }

    // The message leaves the command while its transaction is open. Its handler runs later, on a queue or off a
    // timer Wolverine may have started right then, in a flow of its own: the command it sends saves.
    [Theory]
    [InlineData(Then.PublishAMessage, ":published")]
    [InlineData(Then.ScheduleAMessage, ":scheduled")]
    public async Task The_handler_of_a_message_a_command_handed_to_Wolverine_is_not_inside_that_command(Then then, string suffix)
    {
        using var host = await StartAsync(null, typeof(SendsACommand));
        var label = Label();

        await using (var scope = host.Services.CreateAsyncScope())
            _ = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Ship(label, then));
        SpinWait.SpinUntil(() => !Storage.Of(label + suffix + ":after").StartsWith("nothing", StringComparison.Ordinal), TimeSpan.FromSeconds(20));

        Storage.Of(label + suffix + ":before").Should().Contain(Refused).And.NotContain("invoked from inside a command");
        Storage.Of(label + suffix + ":command").Should().Be(Storage.Saved, "the handler sent a command of its own");
        Storage.Of(label + suffix + ":after").Should().Contain(Refused);
        await host.StopAsync();
    }

    [Fact]
    public async Task A_handler_that_invoked_another_one_is_still_in_its_own_flow()
    {
        using var host = await StartAsync(null, typeof(InvokesAnotherHandler), typeof(InvokedInline));
        var label = Label();

        await InvokeAsync(host, new SaveAround(label));

        Storage.Of(label + ":inner").Should().Contain($"{Refused} SaveInside");
        Storage.Of(label + ":outer").Should().Contain($"{Refused} SaveAround");
        await host.StopAsync();
    }

    // ── Nothing of the mark is left when the handler is over ──

    [Fact]
    public async Task The_flow_that_invoked_a_handler_saves_after_it()
    {
        using var host = await StartAsync(null, typeof(SavesSynchronously), typeof(SavesAfterAnAwait));
        var label = Label();

        await InvokeAsync(host, new SaveNow(Label()));
        Storage.Save(label + ":after-sync");
        await InvokeAsync(host, new SaveLater(Label()));
        Storage.Save(label + ":after-async");

        Storage.Of(label + ":after-sync").Should().Be(Storage.Saved);
        Storage.Of(label + ":after-async").Should().Be(Storage.Saved);
        await host.StopAsync();
    }

    // What Wolverine does with a failed message runs in the flow that ran the handler: an action of the service's
    // error policy must not inherit the mark of a handler that threw.
    [Fact]
    public async Task What_Wolverine_does_after_a_handler_that_threw_is_not_in_its_flow()
    {
        var label = Label();
        using var host = await StartAsync(
            opts => opts.OnException<Boom>().MoveToErrorQueue().And(
                (_, lifecycle, _) =>
                {
                    Storage.Save(((SaveThenFail)lifecycle.Envelope!.Message!).Label + ":policy");
                    return ValueTask.CompletedTask;
                },
                "Record the failure"),
            typeof(FailsAfterSaving));

        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(new SaveThenFail(label));
        // The action runs after Wolverine moved the message to the dead letters: wait for its answer.
        SpinWait.SpinUntil(() => !Storage.Of(label + ":policy").StartsWith("nothing", StringComparison.Ordinal), TimeSpan.FromSeconds(20));

        Storage.Of(label).Should().Contain(Refused);
        Storage.Of(label + ":policy").Should().Be(Storage.Saved);
        await host.StopAsync();
    }

    // A timer, a queue built on first use, a task nobody awaited: each keeps the flow it was started in. The run of
    // the handler is ended, not only taken out of the flow, so such a copy is not a handler any more; and it is ended
    // when the handler throws as well.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Work_that_captured_the_flow_of_a_handler_saves_once_the_handler_is_over(bool theHandlerFails)
    {
        using var host = await StartAsync(opts => opts.OnException<Boom>().MoveToErrorQueue(), typeof(StartsBackgroundWork));
        var label = Label();
        var gate = StartsBackgroundWork.Gates[label] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tracked = await host.TrackActivity().Timeout(TimeSpan.FromSeconds(20)).DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(new SaveInTheBackground(label, theHandlerFails)).AsTask()));
        gate.SetResult();
        await StartsBackgroundWork.Work[label].WaitAsync(TimeSpan.FromSeconds(10));

        tracked.AllExceptions().OfType<Boom>().Any().Should().Be(theHandlerFails);
        Storage.Of(label + ":during").Should().Contain(Refused, "the handler still ran");
        Storage.Of(label + ":after").Should().Be(Storage.Saved, "the handler was over");
        await host.StopAsync();
    }

    // ── Outside a Wolverine handler the sensor costs one read ──

    [Fact]
    public void Outside_a_handler_the_check_allocates_nothing_and_writes_nothing_into_the_flow()
    {
        var storage = typeof(Storage);
        WolverineHandlerFlow.EnsureACommandWrites(storage); // JIT
        var flow = ExecutionContext.Capture();
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 10_000; i++)
            WolverineHandlerFlow.EnsureACommandWrites(storage);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.Should().Be(0);
        // A write into an AsyncLocal replaces the ExecutionContext of the flow; it is the same object.
        ExecutionContext.Capture().Should().BeSameAs(flow);
    }

    [Fact]
    public void Leaving_restores_the_flow_as_it_was()
    {
        var save = () => WolverineHandlerFlow.EnsureACommandWrites(typeof(Storage));

        var run = WolverineHandlerFlow.Enter(typeof(SaveNow));
        save.Should().Throw<InvalidOperationException>().WithMessage("*Storage was saved while Wolverine handled SaveNow*");
        WolverineHandlerFlow.Leave(run);

        save.Should().NotThrow();
        // Leaving a run that is over changes nothing.
        WolverineHandlerFlow.Leave(run);
        save.Should().NotThrow();
    }

    // Without an async method in between (nothing here awaits), only Leave puts the outer handler back.
    [Fact]
    public void Leaving_a_handler_invoked_from_another_one_returns_to_that_one()
    {
        var save = () => WolverineHandlerFlow.EnsureACommandWrites(typeof(Storage));

        var outer = WolverineHandlerFlow.Enter(typeof(SaveAround));
        var inner = WolverineHandlerFlow.Enter(typeof(SaveInside));
        save.Should().Throw<InvalidOperationException>().WithMessage("*while Wolverine handled SaveInside*");
        WolverineHandlerFlow.Leave(inner);
        save.Should().Throw<InvalidOperationException>().WithMessage("*while Wolverine handled SaveAround*");
        WolverineHandlerFlow.Leave(outer);

        save.Should().NotThrow();
    }

    // Review of round 5, В1: the mark is not a switch. Leave ends the run it is given and nothing else; the run of the
    // handler is a local of its generated code. A run the code entered itself, a run of another flow, a run that is
    // over: none of them takes the handler out of its flow.
    [Fact]
    public void Leaving_a_run_that_is_not_the_handlers_does_not_take_the_handler_out_of_its_flow()
    {
        var save = () => WolverineHandlerFlow.EnsureACommandWrites(typeof(Storage));
        WolverineHandlerFlow.Run elsewhere = null!;
        var thread = new Thread(() => elsewhere = WolverineHandlerFlow.Enter(typeof(SaveInside)));
        thread.Start();
        thread.Join();
        var over = WolverineHandlerFlow.Enter(typeof(SaveLater));
        WolverineHandlerFlow.Leave(over);

        var handlers = WolverineHandlerFlow.Enter(typeof(SaveNow));
        WolverineHandlerFlow.Leave(WolverineHandlerFlow.Enter(typeof(SaveInside)));
        WolverineHandlerFlow.Leave(elsewhere);
        WolverineHandlerFlow.Leave(over);

        save.Should().Throw<InvalidOperationException>().WithMessage("*while Wolverine handled SaveNow*");
        WolverineHandlerFlow.Leave(handlers);
        save.Should().NotThrow();
    }

    // The same from inside a handler: the only runs its code can end are the ones it entered itself, and no order of
    // entering and leaving them takes the handler out of its flow (the recheck of round 5, В1).
    [Theory]
    [InlineData(Leaving.Twice)]
    [InlineData(Leaving.OutOfOrder)]
    [InlineData(Leaving.InAnAwaitedMethod)]
    [InlineData(Leaving.AndOneMoreAfterThat)]
    public async Task A_handler_cannot_leave_its_own_flow(Leaving leaving)
    {
        using var host = await StartAsync(null, typeof(LeavesThenSaves));
        var label = Label();

        await InvokeAsync(host, new SaveAfterLeaving(label, leaving));

        Storage.Of(label).Should().Contain($"{Refused} SaveAfterLeaving");
        await host.StopAsync();
    }

    // The probe of the recheck, without a host: two runs of its own, the outer one left first.
    [Fact]
    public void Two_runs_left_out_of_order_do_not_take_the_handler_out_of_its_flow()
    {
        var save = () => WolverineHandlerFlow.EnsureACommandWrites(typeof(Storage));
        var handlers = WolverineHandlerFlow.Enter(typeof(SaveNow));
        var first = WolverineHandlerFlow.Enter(typeof(SaveInside));
        var second = WolverineHandlerFlow.Enter(typeof(SaveInside));

        WolverineHandlerFlow.Leave(first);
        WolverineHandlerFlow.Leave(second);

        save.Should().Throw<InvalidOperationException>("the handler still runs").WithMessage("*while Wolverine handled SaveNow*");
        WolverineHandlerFlow.Leave(handlers);
        save.Should().NotThrow();
    }

    // A flow that captured a run keeps it. The next handler in that flow (an attempt off a timer, and the next one off
    // the timer of that) must not hold on to it, or the runs would pile up.
    [Fact]
    public void A_run_that_is_over_is_not_kept_by_the_next_one()
    {
        var (over, next) = OneRunAfterAnother();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        over.IsAlive.Should().BeFalse();
        WolverineHandlerFlow.Leave(next);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Over, WolverineHandlerFlow.Run Next) OneRunAfterAnother()
    {
        var first = WolverineHandlerFlow.Enter(typeof(SaveNow));
        WolverineHandlerFlow.Leave(first);
        return (new WeakReference(first), WolverineHandlerFlow.Enter(typeof(SaveLater)));
    }

    // The second recheck of round 5: a run that enters in a flow captured from one that still goes, which ends
    // afterwards. One run is never kept for long; a chain of them was, a run for a message, for as long as the service
    // lived. What a run holds is the runs that went when it entered, however many of them overlap.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void Runs_that_overlap_are_not_kept(int overlap)
    {
        var (over, going) = Overlapping(10_000, overlap);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        over.Count(run => run.IsAlive).Should().BeLessThan(10, "the runs that are over must not pile up");
        foreach (var run in going)
            WolverineHandlerFlow.Leave(run);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (List<WeakReference> Over, Queue<WolverineHandlerFlow.Run> Going) Overlapping(int runs, int overlap)
    {
        var over = new List<WeakReference>();
        var going = new Queue<WolverineHandlerFlow.Run>();
        var flow = ExecutionContext.Capture()!;
        for (var i = 0; i < runs; i++)
        {
            ExecutionContext.Run(flow, _ =>
            {
                going.Enqueue(WolverineHandlerFlow.Enter(typeof(SaveNow)));
                flow = ExecutionContext.Capture()!;
            }, null);
            if (going.Count <= overlap)
                continue;

            var ended = going.Dequeue();
            WolverineHandlerFlow.Leave(ended);
            over.Add(new WeakReference(ended));
        }

        return (over, going);
    }

    // The same through Wolverine: every handler starts the next message and does not await it.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_handlers_of_a_poller_are_not_kept(int overlap)
    {
        using var host = await StartAsync(null, typeof(Polls));
        var label = Label();
        var round = Polls.Begin(label, host);

        await InvokeAsync(host, new Poll(label, 300, 300, overlap));

        (await round.Kept.Task.WaitAsync(TimeSpan.FromSeconds(60))).Should().BeLessThan(10);
        await host.StopAsync();
    }
}
