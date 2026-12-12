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

/// <summary>What runs now in this flow: a command or a domain event handler, or nothing.</summary>
internal static class RunningCommand
{
    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>Marks the flow as running <paramref name="name"/>; returns what ran before, for <see cref="Leave"/>.</summary>
    public static string? Enter(string name)
    {
        var outer = Current.Value;
        Current.Value = name;
        return outer;
    }

    public static void Leave(string? outer) => Current.Value = outer;

    /// <summary>Throws when a command is sent while a command or a domain event handler runs.</summary>
    public static void EnsureNone(Type command)
    {
        if (Current.Value is { } sender)
            throw new NestedCommandException(command, sender);
    }

    // The attempt of the command whose transaction is open in this flow: its domain event handlers run in it as well.
    private static readonly AsyncLocal<Attempt?> OpenTransaction = new();

    /// <summary>
    /// Marks the flow as holding the transaction of an attempt of <paramref name="command"/> until the calling async
    /// method returns; the attempt counts the calls to other systems made in it.
    /// </summary>
    public static Attempt BeginAttempt(Type command) => OpenTransaction.Value = new Attempt(command);

    /// <summary>Counts a call to another system; returns the command whose transaction is open, or null outside one.</summary>
    public static Type? CountOutgoingCall()
    {
        if (OpenTransaction.Value is not { } attempt)
            return null;
        Interlocked.Increment(ref attempt.OutgoingCalls);
        return attempt.Command;
    }

    /// <summary>One attempt of a command holding its transaction.</summary>
    internal sealed class Attempt(Type command)
    {
        public Type Command { get; } = command;

        public int OutgoingCalls;
    }
}
