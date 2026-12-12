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

        // A consumer's message stays the message of its command.
        var flow = new Flow(Starter.Command)
        {
            Running = command.Name,
            Consumer = outer?.Consumer,
            CommandSent = outer is { CommandSent: true },
        };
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
        return outer;
    }

    public static void LeaveHandler(string? outer)
    {
        if (Live is not { } flow)
            return;
        flow.Running = outer;
        if (outer is null && flow.StartedBy == Starter.Handler)
            flow.Over = true;
    }

    /// <summary>Whether a command holds its transaction in this flow: a write here belongs to that command.</summary>
    public static bool TransactionIsOpen => Live is { Transaction: not null };

    /// <summary>
    /// Marks the flow as holding the transaction of an attempt of <paramref name="command"/>; <see cref="EndAttempt"/>
    /// ends it. The attempt counts the calls to other systems made in it.
    /// </summary>
    public static Flow BeginAttempt(Type command)
    {
        // Without a flow the behavior runs without the dispatcher (a test): the attempt starts one.
        var flow = Live ?? (Current.Value = new Flow(Starter.Attempt));
        flow.OutgoingCalls = 0;
        flow.CommitAllowed = false;
        flow.Transaction = command;
        return flow;
    }

    /// <summary>The attempt is over, committed or rolled back: the flow holds no transaction.</summary>
    public static void EndAttempt(Flow flow)
    {
        flow.Transaction = null;
        flow.CommitAllowed = false;
        if (flow.StartedBy == Starter.Attempt)
            flow.Over = true;
    }

    /// <summary>Counts a call to another system; returns the command whose transaction is open, or null outside one.</summary>
    public static Type? CountOutgoingCall()
    {
        if (Live is not { Transaction: { } command } flow)
            return null;
        Interlocked.Increment(ref flow.OutgoingCalls);
        return command;
    }

    /// <summary>
    /// Marks the flow as a step of a consumer's message until the calling async method returns; <see cref="Leave"/>
    /// ends it. The message commits once, in the transaction of its command: nothing commits while the consumer
    /// computes the command (<paramref name="commandSent"/> is false), and only an attempt of the command commits
    /// while it is sent.
    /// </summary>
    public static Flow EnterConsumer(string consumer, bool commandSent)
    {
        // A consumer invoked inside a command (IMessageBus.InvokeAsync from a handler) still runs inside it: the
        // command it sends is a nested one.
        var flow = new Flow(Starter.Consumer) { Running = Live?.Running, Consumer = consumer, CommandSent = commandSent };
        Current.Value = flow;
        return flow;
    }

    /// <summary>
    /// Throws when a unit of work commits in this flow and the commit is not the one of a command's transaction, made
    /// by the behavior that holds it: the handler, one of its domain event handlers, a unit of work of another scope, a
    /// second commit of the attempt; and, in the flow of a consumer's message, any commit outside an attempt of its command.
    /// </summary>
    public static void EnsureTheCommandCommits()
    {
        if (Live is not { } flow)
            return;

        if (flow is { Consumer: { } computing, CommandSent: false })
        {
            throw new InvalidOperationException(
                $"Koto: a unit of work committed while {computing}.ToCommandAsync ran. A consumer's message commits once, with " +
                "the command ToCommandAsync returns: that commit carries the mark \"consumed\", so a retry of the message " +
                "does not repeat it. Return the command instead of sending it; a call to another system stays in " +
                "ToCommandAsync, its outcome goes into the returned command.");
        }

        if (flow.Transaction is { } command)
        {
            if (flow.CommitAllowed)
            {
                flow.CommitAllowed = false;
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

        if (flow.Consumer is { } consumer)
        {
            throw new InvalidOperationException(
                $"Koto: a unit of work in this flow committed while {consumer} was sending its command" +
                $"{(flow.Running is { } running ? $" {running}" : "")}, outside the command's transaction. A consumer's " +
                "message commits once, in the transaction of its command: that commit carries the mark \"consumed\", so " +
                "the work and the mark are saved together or not at all, and a retry of the message repeats nothing. " +
                "One unit of work per message: a write of a pipeline behavior or a scope of its own (an audit row) " +
                "belongs to the command. A domain event handler writes it in the command's transaction; a write that " +
                "must survive a rollback is the command's outcome: return a success that says what happened.");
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

    /// <summary>The state of one flow; see <see cref="RunningCommand"/>.</summary>
    internal sealed class Flow(Starter startedBy)
    {
        /// <summary>The command or the domain event handler that runs now; null when none does.</summary>
        public string? Running;

        /// <summary>The command whose attempt holds its transaction now; null outside one.</summary>
        public Type? Transaction;

        /// <summary>The consumer whose message is handled in this flow; null outside one.</summary>
        public string? Consumer;

        /// <summary>The calls to other systems made in the attempt.</summary>
        public int OutgoingCalls;

        /// <summary>Set by the behavior right before its commit: the one commit of the attempt.</summary>
        public bool CommitAllowed;

        /// <summary>Whether the consumer sends its command already (true) or still computes it (false).</summary>
        public bool CommandSent;

        /// <summary>Set when the starter is done; read by tasks that outlived it, on other threads.</summary>
        public volatile bool Over;

        public Starter StartedBy { get; } = startedBy;
    }
}
