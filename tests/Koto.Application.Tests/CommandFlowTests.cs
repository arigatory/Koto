using System.Collections.Concurrent;
using System.Data;
using AwesomeAssertions;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application.Tests;

/// <summary>
/// The state of a command's flow (round 5): who commits in it. In the flow of a consumer's message only an attempt of
/// the consumer's command commits (owner's finding 1, review5-runtime 1); a side commit inside a command says that a
/// unit of work of the flow committed, whoever called it (review5-runtime 3); a flow that outlives its command sees
/// nothing running, and two such flows share nothing.
/// </summary>
public sealed class CommandFlowTests
{
    private sealed class Journal
    {
        public int Commits;
        public int Handled;

        /// <summary>What each commit that was let through got as the mark of a consumer's message.</summary>
        public ConcurrentQueue<object?> MarksAtCommit { get; } = new();

        /// <summary>What the handler of the command got as that mark.</summary>
        public object? MarkSeenByTheHandler { get; set; } = "not asked";

        /// <summary>The transaction a consumer invoked inside a command sees.</summary>
        public Type? TransactionSeenByAConsumerInside { get; set; }

        /// <summary>The commit raises a domain event, as an aggregate the command changed would.</summary>
        public bool TheCommitRaisesAnEvent { get; set; }

        /// <summary>What a domain event handler of the commit got as the mark.</summary>
        public object? MarkSeenByADomainEventHandler { get; set; } = "not asked";
    }

    /// <summary>A unit of work the way the README shows one: the commit asks the sensor first.</summary>
    private sealed class JournalUnitOfWork(Journal journal, DomainEventDispatcher events) : IUnitOfWork
    {
        public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async Task CommitAsync(CancellationToken ct = default)
        {
            CommandTransaction.EnsureTheCommandCommits();
            if (journal.TheCommitRaisesAnEvent)
            {
                IReadOnlyList<IDomainEvent> raised = [new Charged()];
                await events.DispatchAsync(
                    _ =>
                    {
                        var round = raised;
                        raised = [];
                        return Task.FromResult(round);
                    },
                    ct);
            }

            journal.MarksAtCommit.Enqueue(CommandTransaction.MarkOfTheMessage); // what a commit participant would get
            Interlocked.Increment(ref journal.Commits);
        }

        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed record Charge(string Mode = "") : ICommand;

    private sealed class ChargeHandler(Journal journal, IServiceScopeFactory scopes, Signals signals) : ICommandHandler<Charge>
    {
        public async Task<AppResult> HandleAsync(Charge command, CancellationToken ct = default)
        {
            journal.Handled++;
            journal.MarkSeenByTheHandler = CommandTransaction.MarkOfTheMessage;
            switch (command.Mode)
            {
                case "fail once" when journal.Handled == 1:
                    throw new TimeoutException("The database is away.");
                case "a consumer inside":
                    // What IMessageBus.InvokeAsync from a handler does: a consumer computes its command inside this one.
                    _ = await CommandTransaction.OnlyTheCommandCommits("Billing.ChargeOnOrder", command: null, mark: null, () =>
                    {
                        journal.TransactionSeenByAConsumerInside = CommandTransaction.CountOutgoingCall();
                        return Task.FromResult(0);
                    });
                    break;
                case "audit in a scope of its own":
                    await using (var audit = scopes.CreateAsyncScope())
                        await audit.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
                    break;
                case "lose a race once" when journal.Handled == 1:
                    CommandTransaction.CountOutgoingCall();
                    throw new DBConcurrencyException("Another request changed the account at the same time.");
                case "start a flow that outlives the command":
                    // Not awaited: it captures the flow of the command and goes on after the command ended.
                    signals.Outlived = Task.Run(async () =>
                    {
                        await signals.CommandEnded.Task;
                        var transaction = CommandTransaction.CountOutgoingCall();
                        await using var later = scopes.CreateAsyncScope();
                        var sent = await later.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Charge(), ct);
                        await later.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
                        return (transaction, sent.IsSuccess);
                    }, ct);
                    break;
                case "start two flows that outlive the command":
                    // The first one handles a domain event of a commit of its own and stays in the handler.
                    signals.OutlivedInAHandler = Task.Run(async () =>
                    {
                        await signals.CommandEnded.Task;
                        await using var later = scopes.CreateAsyncScope();
                        IReadOnlyList<IDomainEvent> raised = [new Rang()];
                        await later.ServiceProvider.GetRequiredService<DomainEventDispatcher>().DispatchAsync(
                            _ =>
                            {
                                var round = raised;
                                raised = [];
                                return Task.FromResult(round);
                            },
                            ct);
                    }, ct);
                    // The second one sends a command while the first is in its handler.
                    signals.Outlived = Task.Run(async () =>
                    {
                        await signals.HandlerEntered.Task;
                        await using var later = scopes.CreateAsyncScope();
                        var sent = await later.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Charge(), ct);
                        return (CommandTransaction.CountOutgoingCall(), sent.IsSuccess);
                    }, ct);
                    break;
            }

            signals.CallsSeenByTheHandler = CommandTransaction.CountOutgoingCall() is null ? -1 : 1;
            return AppResult.Ok;
        }
    }

    private sealed class Signals
    {
        public TaskCompletionSource CommandEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HandlerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HandlerMayLeave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<(Type? Transaction, bool Sent)>? Outlived { get; set; }
        public Task? OutlivedInAHandler { get; set; }
        public int CallsSeenByTheHandler { get; set; }
    }

    private sealed record Refund : ICommand;

    private sealed class RefundHandler(Journal journal) : ICommandHandler<Refund>
    {
        public Task<AppResult> HandleAsync(Refund command, CancellationToken ct = default)
        {
            journal.Handled++;
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record Charged : DomainEvent;

    private sealed class OnCharged(Journal journal) : IDomainEventHandler<Charged>
    {
        public Task<AppResult> HandleAsync(Charged charged, CancellationToken ct)
        {
            journal.MarkSeenByADomainEventHandler = CommandTransaction.MarkOfTheMessage;
            return Task.FromResult(AppResult.Ok);
        }
    }

    private sealed record Rang : DomainEvent;

    /// <summary>Stays in the handler until the test lets it go.</summary>
    private sealed class OnRang(Signals signals) : IDomainEventHandler<Rang>
    {
        public async Task<AppResult> HandleAsync(Rang rang, CancellationToken ct)
        {
            signals.HandlerEntered.SetResult();
            await signals.HandlerMayLeave.Task;
            return AppResult.Ok;
        }
    }

    /// <summary>A behavior of the service before the transaction: commits a unit of work of a scope of its own.</summary>
    private sealed class AuditFirst<TRequest, TResponse>(IServiceScopeFactory scopes) : IPipelineBehavior<TRequest, TResponse>
    {
        public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
        {
            await using (var audit = scopes.CreateAsyncScope())
                await audit.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
            return await next();
        }
    }

    /// <summary>A behavior of the service before the transaction: commits in a scope of its own after the command.</summary>
    private sealed class AuditAfter<TRequest, TResponse>(IServiceScopeFactory scopes) : IPipelineBehavior<TRequest, TResponse>
    {
        public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
        {
            var response = await next();
            await using (var audit = scopes.CreateAsyncScope())
                await audit.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
            return response;
        }
    }

    private static ServiceProvider Service(Journal journal, bool auditFirst = false, bool auditAfter = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(journal);
        services.AddSingleton<Signals>();
        services.AddScoped<IUnitOfWork, JournalUnitOfWork>();
        services.AddScoped<ICommandHandler<Charge>, ChargeHandler>();
        services.AddScoped<ICommandHandler<Refund>, RefundHandler>();
        services.AddScoped<IDomainEventHandler<Rang>, OnRang>();
        services.AddScoped<IDomainEventHandler<Charged>, OnCharged>();
        services.AddKotoApplication(o =>
        {
            if (auditFirst)
                o.AddBehavior(typeof(AuditFirst<,>));
            if (auditAfter)
                o.AddBehavior(typeof(AuditAfter<,>));
            o.AddTransactionBehavior();
            o.ValidateHandlers = false;
        });
        return services.BuildServiceProvider();
    }

    // What a consumer does around its two steps (IntegrationEventConsumerBase): it computes its command, then sends it.
    private static Task<T> AsAConsumer<T>(string consumer, bool commandSent, Func<Task<T>> step, object? mark = null) =>
        CommandTransaction.OnlyTheCommandCommits(consumer, commandSent ? typeof(Charge) : null, mark, step);

    private static Task<AppResult> SendAsync(ServiceProvider provider, ICommand command) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);

    // ── The flow of a consumer's message ──

    [Fact]
    public async Task In_a_consumers_flow_the_attempt_of_its_command_commits()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var result = await AsAConsumer("Billing.ChargeOnOrder", commandSent: true, () => SendAsync(provider, new Charge()));

        result.IsSuccess.Should().BeTrue();
        journal.Commits.Should().Be(1);
    }

    [Fact]
    public async Task In_a_consumers_flow_a_commit_before_the_commands_transaction_throws_and_the_command_does_not_run()
    {
        var journal = new Journal();
        await using var provider = Service(journal, auditFirst: true);

        var send = () => AsAConsumer("Billing.ChargeOnOrder", commandSent: true, () => SendAsync(provider, new Charge()));

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*a unit of work in this flow committed while Billing.ChargeOnOrder was sending its command Charge, outside the command's transaction*")
            .WithMessage("*One unit of work per message*")
            .WithMessage("*domain event handler*")
            .WithMessage("*the command's outcome*");
        journal.Commits.Should().Be(0);
        journal.Handled.Should().Be(0);
    }

    [Fact]
    public async Task In_a_consumers_flow_nothing_commits_while_the_consumer_computes_its_command()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        // A command sent from ToCommandAsync instead of returned: its own commit is refused too.
        var compute = () => AsAConsumer("Billing.ChargeOnOrder", commandSent: false, () => SendAsync(provider, new Charge()));

        (await compute.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*a unit of work committed while Billing.ChargeOnOrder.ToCommandAsync ran*")
            .WithMessage("*Return the command instead of sending it*");
        journal.Commits.Should().Be(0);
    }

    [Fact]
    public async Task In_a_consumers_flow_the_repeat_of_the_command_commits_as_the_first_attempt_would()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var result = await AsAConsumer("Billing.ChargeOnOrder", commandSent: true, () => SendAsync(provider, new Charge("lose a race once")));

        result.IsSuccess.Should().BeTrue();
        journal.Handled.Should().Be(2);
        journal.Commits.Should().Be(1);
    }

    [Fact]
    public async Task The_consumers_flow_ends_with_its_step()
    {
        var journal = new Journal();
        await using var provider = Service(journal, auditFirst: true);

        _ = await AsAConsumer("Billing.ChargeOnOrder", commandSent: false, () => Task.FromResult(0));
        var result = await SendAsync(provider, new Charge());

        // Not a consumer's flow any more: the behavior's commit in a scope of its own and the command's both pass.
        result.IsSuccess.Should().BeTrue();
        journal.Commits.Should().Be(2);
    }

    // ── A side commit inside a command (review5-runtime 3) ──

    [Fact]
    public async Task A_commit_of_another_scope_inside_the_command_says_a_unit_of_work_of_the_flow_committed()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var send = () => SendAsync(provider, new Charge("audit in a scope of its own"));

        var thrown = (await send.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain("a unit of work in this flow committed while the transaction of Charge is open (Charge was running)")
            .And.Contain("also by a unit of work of another scope")
            .And.Contain("An audit row written in a scope of its own has its place in the command")
            .And.NotContain("was called by");
        journal.Commits.Should().Be(0);
    }

    // ── One state for the flow: what an attempt leaves behind ──

    [Fact]
    public async Task Each_attempt_holds_the_transaction_and_the_flow_holds_none_after_the_command()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        (await SendAsync(provider, new Charge("lose a race once"))).IsSuccess.Should().BeTrue();

        provider.GetRequiredService<Signals>().CallsSeenByTheHandler.Should().Be(1, "the repeat holds the command's transaction as the first attempt did");
        CommandTransaction.CountOutgoingCall().Should().BeNull("the command is over");
    }

    [Fact]
    public async Task A_flow_that_outlives_its_command_sees_nothing_running()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var signals = provider.GetRequiredService<Signals>();

        (await SendAsync(provider, new Charge("start a flow that outlives the command"))).IsSuccess.Should().BeTrue();
        signals.CommandEnded.SetResult();
        var (transaction, sent) = await signals.Outlived!;

        transaction.Should().BeNull("the command that started the flow holds no transaction any more");
        sent.Should().BeTrue("a command sent after the first one ended is not nested in it");
        journal.Commits.Should().Be(3, "the first command, the second one and the direct commit of the outliving flow");
    }

    // The flow of a command that ended is nobody's: what one of the tasks that outlived it runs is not seen by another.
    [Fact]
    public async Task Two_flows_that_outlive_one_command_do_not_see_each_other()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var signals = provider.GetRequiredService<Signals>();

        (await SendAsync(provider, new Charge("start two flows that outlive the command"))).IsSuccess.Should().BeTrue();
        signals.CommandEnded.SetResult();
        var (_, sent) = await signals.Outlived!;
        signals.HandlerMayLeave.SetResult();
        await signals.OutlivedInAHandler!;

        sent.Should().BeTrue("the handler the other task runs is not what runs in this one");
    }

    // ── The mark of a consumer's step does not outlive the step (orchestrator's review of round 5) ──

    // A task the step started and did not await (a lazy background loop, a timer) is free once the step is over.
    [Theory]
    [InlineData(false)] // started while the consumer computed its command
    [InlineData(true)] // started while it sent the command, before the dispatcher
    public async Task A_task_that_outlives_a_step_of_the_consumer_commits_and_sends_a_command(bool commandSent)
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var stepEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? outlived = null;

        _ = await AsAConsumer("Billing.ChargeOnOrder", commandSent, () =>
        {
            outlived = Task.Run(async () =>
            {
                await stepEnded.Task;
                await using var later = provider.CreateAsyncScope();
                await later.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
                return (await later.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new Charge())).IsSuccess;
            });
            return Task.FromResult(0);
        });
        stepEnded.SetResult();

        (await outlived!).Should().BeTrue();
        journal.Commits.Should().Be(2, "the direct commit of the task and the command it sent");
    }

    // The mark lives in the step, not in the flow of whoever calls it: a caller that is not async is not marked either.
    [Fact]
    public async Task A_step_does_not_mark_the_flow_of_its_caller()
    {
        var running = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = () => CommandTransaction.EnsureTheCommandCommits();

        var step = CallAStepWithoutAwaitingIt(running.Task);

        commit.Should().NotThrow("the step still runs, and it is not this flow");
        running.SetResult(0);
        await step;
        commit.Should().NotThrow();

        // Not an async method: what it sets in its flow stays in the flow of its caller.
        static Task<int> CallAStepWithoutAwaitingIt(Task<int> work) =>
            CommandTransaction.OnlyTheCommandCommits("Billing.ChargeOnOrder", command: null, mark: null, () => work);
    }

    // The step that throws is over as well.
    [Fact]
    public async Task A_task_that_outlives_a_failed_step_of_the_consumer_commits()
    {
        var stepEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? outlived = null;

        var step = () => AsAConsumer<int>("Billing.ChargeOnOrder", commandSent: true, () =>
        {
            outlived = Task.Run(async () =>
            {
                await stepEnded.Task;
                CommandTransaction.EnsureTheCommandCommits();
            });
            throw new TimeoutException("the broker is away");
        });

        await step.Should().ThrowAsync<TimeoutException>();
        stepEnded.SetResult();
        await outlived!;
    }

    // ── One command per message, committed once (the orchestrator's decision on a second command) ──

    // A wrapper of the dispatcher that sends a command of its own before the consumer's: its commit is not the commit
    // of the message, so it does not happen, and neither does anything after it.
    [Fact]
    public async Task In_a_consumers_flow_a_command_of_another_type_does_not_commit()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var send = () => AsAConsumer("Billing.ChargeOnOrder", commandSent: true, async () =>
        {
            _ = await SendAsync(provider, new Refund());
            return await SendAsync(provider, new Charge());
        });

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Refund committed while Billing.ChargeOnOrder was sending its command Charge*")
            .WithMessage("*One command per message*")
            .WithMessage("*the next message*");
        journal.Commits.Should().Be(0);
    }

    [Fact]
    public async Task In_a_consumers_flow_a_command_of_another_type_does_not_commit_after_the_consumers_command_either()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var send = () => AsAConsumer("Billing.ChargeOnOrder", commandSent: true, async () =>
        {
            var charged = await SendAsync(provider, new Charge());
            _ = await SendAsync(provider, new Refund());
            return charged;
        });

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Refund committed while Billing.ChargeOnOrder was sending its command Charge*");
        journal.Commits.Should().Be(1, "the consumer's command committed, the second command did not");
    }

    [Fact]
    public async Task In_a_consumers_flow_the_command_sent_again_after_it_committed_does_not_commit()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var send = () => AsAConsumer("Billing.ChargeOnOrder", commandSent: true, async () =>
        {
            _ = await SendAsync(provider, new Charge());
            return await SendAsync(provider, new Charge());
        });

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Charge committed a second time while Billing.ChargeOnOrder was sending it for one message*")
            .WithMessage("*an attempt repeated after a rollback is fine*");
        journal.Commits.Should().Be(1);
        journal.Handled.Should().Be(2, "the second run was rolled back");
    }

    // Nothing was committed by the first sending, so the second one is the commit of the message.
    [Fact]
    public async Task In_a_consumers_flow_the_command_sent_again_after_it_failed_commits()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var mark = new object();

        var result = await AsAConsumer(
            "Billing.ChargeOnOrder",
            commandSent: true,
            async () =>
            {
                try
                {
                    return await SendAsync(provider, new Charge("fail once"));
                }
                catch (TimeoutException)
                {
                    return await SendAsync(provider, new Charge("fail once"));
                }
            },
            mark);

        result.IsSuccess.Should().BeTrue();
        journal.Commits.Should().Be(1);
        journal.MarksAtCommit.Should().Equal(mark);
    }

    // ── The mark of the message goes to the commit of its command and to nothing else (review Б-1) ──

    [Fact]
    public async Task The_mark_of_the_message_is_handed_to_the_commit_of_the_consumers_command_only()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var mark = new object();
        object? inTheStep = "not asked";

        _ = await AsAConsumer(
            "Billing.ChargeOnOrder",
            commandSent: true,
            () =>
            {
                inTheStep = CommandTransaction.MarkOfTheMessage;
                return SendAsync(provider, new Charge("lose a race once"));
            },
            mark);

        inTheStep.Should().BeNull("the step is not a commit");
        journal.MarkSeenByTheHandler.Should().BeNull("the handler is not a commit");
        journal.MarksAtCommit.Should().Equal(mark);
        CommandTransaction.MarkOfTheMessage.Should().BeNull("the message is handled");
    }

    // A task the consumer's command started and did not await: after the command its commits are its own, and so is
    // the command it sends. Before the fix the mark stayed in its ExecutionContext and went into them.
    [Fact]
    public async Task A_task_that_outlives_the_consumers_command_gets_no_mark_for_its_commits()
    {
        var journal = new Journal();
        await using var provider = Service(journal);
        var signals = provider.GetRequiredService<Signals>();
        var mark = new object();

        _ = await AsAConsumer(
            "Billing.ChargeOnOrder",
            commandSent: true,
            async () =>
            {
                var sent = await SendAsync(provider, new Charge("start a flow that outlives the command"));
                // The command is over, the step is not: the window between the two.
                signals.CommandEnded.SetResult();
                _ = await signals.Outlived!;
                return sent;
            },
            mark);

        journal.Commits.Should().Be(3, "the consumer's command, the command of the task and its direct commit");
        journal.MarksAtCommit.Should().Equal(mark, null, null);
    }

    // ── A consumer invoked inside a command sees the command's transaction (review Б-2) ──

    [Fact]
    public async Task A_consumer_invoked_inside_a_command_still_sees_the_commands_transaction()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        (await SendAsync(provider, new Charge("a consumer inside"))).IsSuccess.Should().BeTrue();

        journal.TransactionSeenByAConsumerInside.Should().Be(
            typeof(Charge), "the outer command holds its transaction: a call to another system made here is one of its attempt");
    }

    // ── The end of an attempt (review Б-3) ──

    // Outside a consumer's message a behavior before the transaction may commit in a scope of its own, also after the
    // command: the attempt is over, its transaction is not open any more.
    [Fact]
    public async Task A_behavior_before_the_transaction_commits_after_the_command_outside_a_consumer()
    {
        var journal = new Journal();
        await using var provider = Service(journal, auditAfter: true);

        (await SendAsync(provider, new Charge())).IsSuccess.Should().BeTrue();

        journal.Commits.Should().Be(2);
    }

    // ── A step of a message does not run inside another one (recheck of round 5, П-1) ──

    // ToCommandAsync wraps a command of its own into a step of its own. The inner step would replace the rule of the
    // outer one, "nothing commits while the consumer computes its command".
    [Fact]
    public async Task A_step_inside_the_computing_step_is_refused_and_its_command_does_not_run()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var compute = () => AsAConsumer("Billing.ChargeOnOrder", commandSent: false, () =>
            CommandTransaction.OnlyTheCommandCommits("Billing.RefundOnOrder", typeof(Refund), mark: null, () => SendAsync(provider, new Refund())));

        (await compute.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Billing.RefundOnOrder started a step of a message while Billing.ChargeOnOrder computed its command*")
            .WithMessage("*does not run inside another one*");
        journal.Commits.Should().Be(0);
        journal.Handled.Should().Be(0);
    }

    // A wrapper of the dispatcher that met "One command per message" and wrapped its second command into a step of its
    // own: that command would commit without the mark, apart from the work of the message.
    [Fact]
    public async Task A_step_inside_the_sending_step_is_refused_and_its_command_does_not_run()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var send = () => AsAConsumer(
            "Billing.ChargeOnOrder",
            commandSent: true,
            async () =>
            {
                _ = await CommandTransaction.OnlyTheCommandCommits(
                    "Billing.RefundOnOrder", typeof(Refund), mark: null, () => SendAsync(provider, new Refund()));
                return await SendAsync(provider, new Charge());
            },
            mark: new object());

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Billing.RefundOnOrder started a step of a message while Billing.ChargeOnOrder was sending its command Charge*");
        journal.Commits.Should().Be(0);
        journal.Handled.Should().Be(0);
    }

    // A consumer invoked inside the command of the step (IMessageBus.InvokeAsync from its handler) runs inside that
    // command, not inside the step: it computes its command as before and sees the command's transaction.
    [Fact]
    public async Task A_consumer_invoked_inside_the_command_of_a_step_is_not_a_step_inside_a_step()
    {
        var journal = new Journal();
        await using var provider = Service(journal);

        var result = await AsAConsumer("Billing.ChargeOnOrder", commandSent: true, () => SendAsync(provider, new Charge("a consumer inside")));

        result.IsSuccess.Should().BeTrue();
        journal.TransactionSeenByAConsumerInside.Should().Be(typeof(Charge));
        journal.Commits.Should().Be(1);
    }

    // ── The mark is for the participants of the commit, not for its domain event handlers (recheck, П-2) ──

    [Fact]
    public async Task A_domain_event_handler_of_the_commit_gets_no_mark_and_the_participant_after_it_does()
    {
        var journal = new Journal { TheCommitRaisesAnEvent = true };
        await using var provider = Service(journal);
        var mark = new object();

        var result = await AsAConsumer("Billing.ChargeOnOrder", commandSent: true, () => SendAsync(provider, new Charge()), mark);

        result.IsSuccess.Should().BeTrue();
        journal.MarkSeenByADomainEventHandler.Should().BeNull("a handler runs in the commit, but it is not the one that writes the mark");
        journal.MarksAtCommit.Should().Equal(mark);
    }
}
