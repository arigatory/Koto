namespace Koto.Application;

/// <summary>
/// The Wolverine handler that runs in this flow, for the sensor at the point of a write (ADR-042). Only the Koto unit
/// of work commits: a Wolverine handler (a consumer, a subscriber of a worker) sends a command through
/// <see cref="ICqrsDispatcher"/>, and the command's handler makes the write. The start-up check of
/// <c>Koto.Messaging.Wolverine</c> finds a handler that takes storage by its registrations; a service built by a
/// factory hides it from that check, so the write itself is checked here: a save of the service's storage in the flow
/// of a Wolverine handler, outside the transaction of a command that handler sent, throws before anything is written.
/// <para>
/// <c>Koto.Messaging.Wolverine</c> marks the flow around every handler (<see cref="Enter"/>, <see cref="Leave"/>);
/// <c>KotoDbContext</c> and the Marten session call <see cref="EnsureACommandWrites"/> before they save. Outside a
/// Wolverine handler (a request, a scheduled job, a test) the check reads one <see cref="AsyncLocal{T}"/> and returns:
/// it writes nothing into the flow and allocates nothing.
/// </para>
/// </summary>
public static class WolverineHandlerFlow
{
    private static readonly AsyncLocal<Run?> Current = new();

    /// <summary>
    /// Marks the flow as running a Wolverine handler of <paramref name="message"/> until <see cref="Leave"/>. Called by
    /// the code <c>Koto.Messaging.Wolverine</c> puts first into every handler.
    /// </summary>
    /// <param name="message">The type of the message the handler takes; named by the exception.</param>
    public static void Enter(Type message)
    {
        ArgumentNullException.ThrowIfNull(message);
        // A handler invoked inline from another one (IMessageBus.InvokeAsync) returns to it. A run that has ended is
        // not kept: a flow that captured it (a timer that fires the next attempt, and that one the next) would
        // otherwise grow a chain of them.
        var outer = Current.Value is { Running: true } running ? running : null;
        Current.Value = new Run(message, outer, RunningCommand.TransactionIsOpen);
    }

    /// <summary>
    /// The handler is over, with or without an exception. The run is ended as well as taken out of the flow: whatever
    /// captured the flow while the handler ran (a timer, a queue Wolverine built, a task nobody awaited) holds a run
    /// that has ended and is not a Wolverine handler any more.
    /// </summary>
    public static void Leave()
    {
        if (Current.Value is not { } run)
            return;
        run.Running = false;
        Current.Value = run.Outer;
    }

    /// <summary>
    /// Called by storage right before it saves. Throws <see cref="InvalidOperationException"/> when a Wolverine handler
    /// runs in this flow and the save does not belong to a command the handler sent: no transaction of a command is
    /// open here, or the handler itself was invoked from inside a command, in a scope and a connection of its own.
    /// Outside a Wolverine handler it does nothing.
    /// </summary>
    /// <param name="storage">What is being saved (the type of the DbContext, <c>IDocumentSession</c>); named by the exception.</param>
    public static void EnsureACommandWrites(Type storage)
    {
        if (Current.Value is not { Running: true } run)
            return;
        if (RunningCommand.TransactionIsOpen && !run.InsideACommand)
            return;

        ArgumentNullException.ThrowIfNull(storage);
        throw new InvalidOperationException(
            $"Koto: {storage.Name} was saved while Wolverine handled {run.Message.Name}, outside the transaction of a " +
            "command, and nothing was written. Only the Koto unit of work commits (ADR-042): a Wolverine handler sends a " +
            "command through ICqrsDispatcher, and the command's handler makes the write; a consumer of an integration " +
            "event derives from IntegrationEventConsumerBase<TEvent> and returns the command from ToCommandAsync." +
            (run.InsideACommand
                ? " This handler was invoked from inside a command, in a scope of its own: its save is not part of that " +
                  "command's transaction."
                : ""));
    }

    /// <summary>One run of a Wolverine handler.</summary>
    private sealed class Run(Type message, Run? outer, bool insideACommand)
    {
        public Type Message { get; } = message;

        /// <summary>The handler that invoked this one inline, to return to.</summary>
        public Run? Outer { get; } = outer;

        /// <summary>
        /// A command held its transaction when the handler started: the handler was invoked from inside it. A command
        /// never sends a command, so nothing this handler saves belongs to a command.
        /// </summary>
        public bool InsideACommand { get; } = insideACommand;

        /// <summary>Read by every flow that captured the run, on any thread.</summary>
        public volatile bool Running = true;
    }
}
