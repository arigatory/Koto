namespace Koto.Application;

/// <summary>
/// A command was sent from inside another command or from a domain event handler (ADR-040, ADR-042). A command never
/// sends a command: its work is one transaction, and a refusal anywhere in it rolls all of it back. Compose through
/// domain events (an <see cref="IDomainEventHandler{TEvent}"/> changes the second aggregate in the same transaction),
/// share logic in a domain or application service, or let the caller (an endpoint, a job, a consumer) send the
/// commands one after another, each in its own transaction.
/// </summary>
public sealed class NestedCommandException : InvalidOperationException
{
    /// <summary>Creates the exception for <paramref name="command"/> sent inside <paramref name="sender"/>.</summary>
    public NestedCommandException(Type command, string sender)
        : base($"Koto: {command?.Name} was sent from inside {sender}. A command never sends another command, and a domain " +
               "event handler does not either. Compose through domain events (an IDomainEventHandler<TEvent> changes the " +
               "second aggregate in the same transaction), share logic in a domain or application service, or let the " +
               "caller (an endpoint, a job, a consumer) send the commands one after another, each in its own transaction.")
    {
        ArgumentNullException.ThrowIfNull(command);
        Command = command;
        Sender = sender;
    }

    /// <summary>The command that was sent.</summary>
    public Type Command { get; }

    /// <summary>The command or domain event handler it was sent from.</summary>
    public string Sender { get; }
}

/// <summary>
/// What runs now in this flow: a command or a domain event handler, the transaction an attempt of the command holds,
/// and the message a consumer handles. One object in one <see cref="AsyncLocal{T}"/>: whoever starts the flow (the
/// dispatcher for a command) puts it there, and everything below (the transaction behavior, the domain event handlers)
/// changes that object in place. When the starter is done the flow is over: a task that started inside the command
/// or inside a step of a consumer's message and outlived it sees nothing running, and starts a flow of its own
/// instead of changing this one.
/// </summary>
internal static class RunningCommand
{
    private static readonly AsyncLocal<Flow?> Current = new();

    private static Flow? Live => Current.Value is { Over: false } flow ? flow : null;

    /// <summary>
    /// Marks the flow as running <paramref name="command"/> until the calling async method returns; <see cref="Leave"/>
    /// ends it. Throws when a command or a domain event handler runs already: a command never sends a command.
    /// </summary>
    public static Flow Enter(Type command)
    {
        var outer = Live;
        if (outer?.Running is { } sender)
            throw new NestedCommandException(command, sender);

        // A consumer's message stays the message of the commands sent while it is handled.
        var flow = new Flow(Starter.Command) { Running = command.Name, Step = outer?.Step };
        Current.Value = flow;
        return flow;
    }

    /// <summary>The command of <see cref="Enter"/> or the step of <see cref="EnterConsumer"/> ended.</summary>
    public static void Leave(Flow flow) => flow.Over = true;

    /// <summary>
    /// Marks the flow as running the domain event handler <paramref name="handler"/>; returns what ran before, for
    /// <see cref="LeaveHandler"/>. A commit outside a command (a test that writes its data) has no flow yet: it gets one
    /// for this handler.
    /// </summary>
    public static string? EnterHandler(string handler)
    {
        var flow = Live ?? (Current.Value = new Flow(Starter.Handler));
        var outer = flow.Running;
        flow.Running = handler;
        // The handler runs inside the commit, but it is not the commit: the mark of a consumer's message is for the
        // participants that write in the transaction after the handlers.
        if (flow.Commit == CommitState.Running)
            flow.Commit = CommitState.Handling;
        return outer;
    }

    public static void LeaveHandler(string? outer)
    {
        if (Live is not { } flow)
            return;
        flow.Running = outer;
        if (flow.Commit == CommitState.Handling)
            flow.Commit = CommitState.Running;
        if (outer is null && flow.StartedBy == Starter.Handler)
            flow.Over = true;
    }

    /// <summary>Whether a command holds its transaction in this flow: a write here belongs to that command.</summary>
    public static bool TransactionIsOpen => Holder(Live) is not null;

    // The flow whose attempt holds the transaction this flow sees: its own, or the one of the command a consumer was
    // invoked inside of (IMessageBus.InvokeAsync from a handler). Such a consumer sees that transaction and counts
    // its calls into that attempt; it commits nothing.
    private static Flow? Holder(Flow? flow) =>
        flow is null || flow.Transaction is not null ? flow
        : flow.Step?.Inside is { Over: false, Transaction: not null } outer ? outer
        : null;

    /// <summary>
    /// Marks the flow as holding the transaction of an attempt of <paramref name="command"/>; <see cref="EndAttempt"/>
    /// ends it. The attempt counts the calls to other systems made in it.
    /// </summary>
    public static Flow BeginAttempt(Type command)
    {
        // Without a flow the behavior runs without the dispatcher (a test): the attempt starts one.
        var flow = Live ?? (Current.Value = new Flow(Starter.Attempt));
        flow.OutgoingCalls = 0;
        flow.Commit = CommitState.None;
        flow.Transaction = command;
        flow.Attempt = new object();
        return flow;
    }

    /// <summary>
    /// The attempt that holds its transaction in this flow, one object per attempt; null outside one. What belongs to
    /// an attempt (the read models it asked to refresh) is told from the next attempt by it.
    /// </summary>
    public static object? Attempt => Live?.Attempt;

    /// <summary>
    /// Where this flow is when it belongs to a command or to a step of a consumer's message and no attempt of a
    /// command holds its transaction: a pipeline behavior before the transaction or after it, the time between two
    /// attempts, a consumer computing its command. Null inside an attempt and outside any command (a test that commits
    /// by itself). What belongs to an attempt and is asked for here would be dropped when the attempt starts.
    /// </summary>
    public static string? OutsideItsTransaction => Live switch
    {
        { Attempt: not null } => null,
        { StartedBy: Starter.Command, Running: { } command } => $"in the pipeline of {command}",
        { StartedBy: Starter.Consumer, Step: { } step } => step.Command is null
            ? $"while {step.Consumer} computed its command (ToCommandAsync)"
            : $"while {step.Consumer} was sending {step.Command.Name}",
        _ => null,
    };

    /// <summary>The behavior that holds the transaction is about to commit it: the one commit of the attempt.</summary>
    public static void AllowTheCommit(Flow flow) => flow.Commit = CommitState.Allowed;

    /// <summary>The attempt committed. In a step of a consumer's message that was the commit of the message.</summary>
    public static void Committed(Flow flow)
    {
        if (flow.Step is { } step)
            step.Committed = true;
    }

    /// <summary>The attempt is over, committed or rolled back: the flow holds no transaction.</summary>
    public static void EndAttempt(Flow flow)
    {
        flow.Transaction = null;
        flow.Attempt = null;
        flow.Commit = CommitState.None;
        if (flow.StartedBy == Starter.Attempt)
            flow.Over = true;
    }

    /// <summary>Counts a call to another system; returns the command whose transaction is open, or null outside one.</summary>
    public static Type? CountOutgoingCall()
    {
        if (Holder(Live) is not { Transaction: { } command } flow)
            return null;
        Interlocked.Increment(ref flow.OutgoingCalls);
        return command;
    }

    /// <summary>
    /// Marks the flow as a step of a consumer's message until the calling async method returns; <see cref="Leave"/>
    /// ends it. The message commits once, in the transaction of its command: nothing commits while the consumer
    /// computes the command (<paramref name="command"/> is null), and only an attempt of <paramref name="command"/>
    /// commits while it is sent, once. That commit, and no other, gets <paramref name="mark"/>
    /// (<see cref="MarkOfTheMessage"/>).
    /// </summary>
    public static Flow EnterConsumer(string consumer, Type? command, object? mark)
    {
        var outer = Live;
        if (outer is { StartedBy: Starter.Consumer, Step: { } running })
        {
            // A step of its own would replace the rules of the message it runs in: a command sent in it would commit
            // while the consumer computes its command, or apart from the message's mark.
            throw new InvalidOperationException(
                $"Koto: {consumer} started a step of a message while {running.Consumer} " +
                (running.Command is null ? "computed its command (ToCommandAsync)" : $"was sending its command {running.Command.Name}") +
                ". A step of a consumer's message does not run inside another one: a consumer's message is one command " +
                "and one commit, and a command sent in a step of its own would commit apart from that message and its " +
                "mark \"consumed\". Return the command from ToCommandAsync instead of handling a message there; what " +
                "must follow is the next message: an integration event of the command, whose consumer sends the next " +
                "command.");
        }

        // A consumer invoked inside a command (IMessageBus.InvokeAsync from a handler) still runs inside it: the
        // command it sends is a nested one, and the transaction of the outer command stays the one it sees.
        var flow = new Flow(Starter.Consumer)
        {
            Running = outer?.Running,
            Step = new ConsumerStep(consumer, command, mark, inside: outer),
        };
        Current.Value = flow;
        return flow;
    }

    /// <summary>
    /// The mark of the consumer's message, for the commit that carries it: non-null only while a unit of work commits
    /// an attempt of the consumer's command in this flow, after <see cref="EnsureTheCommandCommits"/> let it, and
    /// outside its domain event handlers. The command's handler, a domain event handler of the commit, a commit of
    /// anything else and a task that outlived the command or the step get null.
    /// </summary>
    public static object? MarkOfTheMessage => Live is { Commit: CommitState.Running, Step: { } step } ? step.Mark : null;

    /// <summary>
    /// Throws when a unit of work commits in this flow and the commit is not the one of a command's transaction, made
    /// by the behavior that holds it: the handler, one of its domain event handlers, a unit of work of another scope, a
    /// second commit of the attempt; and, in the flow of a consumer's message, any commit but the first that succeeds
    /// of an attempt of the consumer's command.
    /// </summary>
    public static void EnsureTheCommandCommits()
    {
        if (Live is not { } flow)
            return;

        var step = flow.Step;
        if (step is { Command: null })
        {
            throw new InvalidOperationException(
                $"Koto: a unit of work committed while {step.Consumer}.ToCommandAsync ran. A consumer's message commits once, with " +
                "the command ToCommandAsync returns: that commit carries the mark \"consumed\", so a retry of the message " +
                "does not repeat it. Return the command instead of sending it; a call to another system stays in " +
                "ToCommandAsync, its outcome goes into the returned command.");
        }

        if (flow.Transaction is { } command)
        {
            if (flow.Commit == CommitState.Allowed)
            {
                flow.Commit = CommitState.None;
                if (step is not null)
                    EnsureTheMessageCommits(step, command);
                flow.Commit = CommitState.Running;
                return;
            }

            throw new InvalidOperationException(
                $"Koto: a unit of work in this flow committed while the transaction of {command.Name} is open " +
                $"({flow.Running ?? command.Name} was running). The transaction commits when the handler returns a success " +
                "and rolls back on a refusal (TransactionBehavior); a commit in the middle, also by a unit of work of " +
                "another scope, would commit a part of the command on its own. Return the result instead. An audit row " +
                "written in a scope of its own has its place in the command: a domain event handler writes it in the " +
                "command's transaction, and a write that must survive a refusal belongs to a success: return an outcome " +
                "that says what happened, and let the endpoint answer it with the refusal.");
        }

        if (step is not null)
        {
            throw new InvalidOperationException(
                $"Koto: a unit of work in this flow committed while {step.Consumer} was sending its command " +
                $"{step.Command.Name}, outside the command's transaction. A consumer's " +
                "message commits once, in the transaction of its command: that commit carries the mark \"consumed\", so " +
                "the work and the mark are saved together or not at all, and a retry of the message repeats nothing. " +
                "One unit of work per message: a write of a pipeline behavior or a scope of its own (an audit row) " +
                "belongs to the command. A domain event handler writes it in the command's transaction; a write that " +
                "must survive a rollback is the command's outcome: return a success that says what happened.");
        }
    }

    // In a step of a consumer's message the commit of an attempt is the commit of the message: of the consumer's
    // command, and the first one that succeeds.
    private static void EnsureTheMessageCommits(ConsumerStep step, Type command)
    {
        if (command != step.Command)
        {
            throw new InvalidOperationException(
                $"Koto: {command.Name} committed while {step.Consumer} was sending its command {step.Command!.Name}. " +
                "A consumer's message commits once, in the transaction of its command: that commit carries the mark " +
                "\"consumed\", so the work and the mark are saved together or not at all, and a retry of the message " +
                $"repeats nothing. One command per message: what {command.Name} writes belongs to {step.Command.Name} " +
                "(a domain event handler writes it in the command's transaction), and a command that must follow is " +
                $"the next message: an integration event published by {step.Command.Name}, whose consumer sends it.");
        }

        if (step.Committed)
        {
            throw new InvalidOperationException(
                $"Koto: {command.Name} committed a second time while {step.Consumer} was sending it for one message. " +
                "The message's command has committed already, with the mark \"consumed\": a commit after it is not " +
                "covered by the mark, and if it failed, the retry of the message would be skipped. A consumer's " +
                "message commits once: an attempt repeated after a rollback is fine, the command sent again after it " +
                "succeeded is not. What must follow is the next message: an integration event published by the " +
                "command, whose consumer sends the next command.");
        }
    }

    /// <summary>Who put a flow into <see cref="Current"/> and ends it.</summary>
    internal enum Starter : byte
    {
        /// <summary>The dispatcher, for a command.</summary>
        Command,

        /// <summary>A domain event handler of a commit outside a command.</summary>
        Handler,

        /// <summary>The transaction behavior run without the dispatcher.</summary>
        Attempt,

        /// <summary>A consumer, for a step of its message.</summary>
        Consumer,
    }

    /// <summary>The one commit of an attempt, from the behavior that allows it to the end of the attempt.</summary>
    internal enum CommitState : byte
    {
        /// <summary>No commit is expected: any commit of a unit of work in the flow throws.</summary>
        None,

        /// <summary>The behavior that holds the transaction is about to commit it.</summary>
        Allowed,

        /// <summary>The sensor let the commit through: the unit of work saves and its participants write.</summary>
        Running,

        /// <summary>A domain event handler of that commit runs.</summary>
        Handling,
    }

    /// <summary>The state of one flow; see <see cref="RunningCommand"/>.</summary>
    internal sealed class Flow(Starter startedBy)
    {
        /// <summary>The command or the domain event handler that runs now; null when none does.</summary>
        public string? Running;

        /// <summary>The command whose attempt holds its transaction now; null outside one.</summary>
        public Type? Transaction;

        /// <summary>The attempt that holds the transaction now, a new object for each; null outside one.</summary>
        public object? Attempt;

        /// <summary>The step of a consumer's message this flow belongs to; null outside one.</summary>
        public ConsumerStep? Step;

        /// <summary>The calls to other systems made in the attempt.</summary>
        public int OutgoingCalls;

        /// <summary>Where the one commit of the attempt is.</summary>
        public CommitState Commit;

        /// <summary>Set when the starter is done; read by tasks that outlived it, on other threads.</summary>
        public volatile bool Over;

        public Starter StartedBy { get; } = startedBy;
    }

    /// <summary>
    /// A step of a consumer's message: the consumer computes its command (<see cref="Command"/> is null) or sends it.
    /// Shared by the flow of the step and the flows of the commands sent in it.
    /// </summary>
    internal sealed class ConsumerStep(string consumer, Type? command, object? mark, Flow? inside)
    {
        /// <summary>The consumer, as the exceptions name it.</summary>
        public string Consumer { get; } = consumer;

        /// <summary>The command the consumer sends for the message; null while it computes it.</summary>
        public Type? Command { get; } = command;

        /// <summary>What the commit of the message carries: the consumer's mark "consumed".</summary>
        public object? Mark { get; } = mark;

        /// <summary>The flow of the command or the domain event handler the consumer was invoked inside of.</summary>
        public Flow? Inside { get; } = inside;

        /// <summary>An attempt of the command committed: the message is saved, nothing else commits for it.</summary>
        public volatile bool Committed;
    }
}
