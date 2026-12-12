using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Koto.Application;

/// <summary>
/// The transaction a command holds in this flow, for sensors of calls to other systems. Koto.Observability counts
/// every call of an <c>HttpClient</c> from <c>IHttpClientFactory</c> here; the warning about a slow transaction
/// (event 1102) then says how many calls the attempt made, or that it made none. In a service where nothing counts
/// them (<see cref="WatchOutgoingCalls"/> was not called) the warning says the calls are not counted.
/// </summary>
public static class CommandTransaction
{
    /// <summary>
    /// Counts a call to another system made in this flow. Returns the command whose transaction is open here, also
    /// when the call comes from one of its domain event handlers, or <c>null</c> outside a command transaction (a
    /// query, code outside the dispatcher): then nothing is counted.
    /// </summary>
    public static Type? CountOutgoingCall() => RunningCommand.CountOutgoingCall();

    /// <summary>
    /// Called by a unit of work at the start of <see cref="IUnitOfWork.CommitAsync"/>. Throws
    /// <see cref="InvalidOperationException"/> when the commit does not come from the command's own transaction: the
    /// handler, one of its domain event handlers or a unit of work of another scope commits while the transaction is
    /// open. In the flow of a consumer's message (<see cref="OnlyTheCommandCommits"/>) it also throws for every commit
    /// but one: the first that succeeds of an attempt of the consumer's command. A commit outside a command's
    /// transaction, a commit of another command and a commit after the command committed all throw. Outside a command
    /// and a message it does nothing.
    /// </summary>
    public static void EnsureTheCommandCommits() => RunningCommand.EnsureTheCommandCommits();

    /// <summary>
    /// Runs a step of a consumer's message (<c>IntegrationEventConsumerBase</c> of Koto.Messaging.Wolverine): while
    /// <paramref name="step"/> runs, the message commits once in its flow, in the transaction of its command (ADR-042).
    /// That commit carries the consumer's mark "consumed", so any other commit of a unit of work in the flow throws
    /// (<see cref="EnsureTheCommandCommits"/>): it would carry the mark away without the work, or repeat on a retry of
    /// the message. The rule holds for the step and what it awaits, and ends with it: the caller's flow is never
    /// marked, and a task the step started without awaiting it is free once the step is over.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The flow is a step of a consumer's message already: a step does not run inside another one. A consumer invoked
    /// inside a command (also the command of a step) runs inside that command and is not refused.
    /// </exception>
    /// <param name="consumer">The consumer, as the exception names it.</param>
    /// <param name="command">
    /// <c>null</c> while the consumer computes its command: nothing commits yet. The type of the command while the
    /// consumer sends it: an attempt of that command commits, once, and nothing else does. An attempt repeated after a
    /// rollback commits; a command of another type, or the same command sent again after it committed, does not.
    /// </param>
    /// <param name="mark">
    /// What the commit of the message carries, an object of the consumer's own (its mark "consumed");
    /// <see cref="MarkOfTheMessage"/> hands it to that commit and to nothing else. <c>null</c> when there is none.
    /// </param>
    /// <param name="step">The step: computing the command, or sending it.</param>
    public static async Task<T> OnlyTheCommandCommits<T>(string consumer, Type? command, object? mark, Func<Task<T>> step)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumer);
        ArgumentNullException.ThrowIfNull(step);
        // Set in this async method: what the step awaits sees it, the caller never does.
        var flow = RunningCommand.EnterConsumer(consumer, command, mark);
        try
        {
            return await step().ConfigureAwait(false);
        }
        finally
        {
            RunningCommand.Leave(flow);
        }
    }

    /// <summary>
    /// For an <see cref="ICommitParticipant"/> of a consumer of messages: the <c>mark</c> the consumer gave to
    /// <see cref="OnlyTheCommandCommits"/>, while a unit of work commits an attempt of the consumer's command in this
    /// flow (after <see cref="EnsureTheCommandCommits"/> let that commit through, and outside the domain event handlers
    /// that commit runs), and <c>null</c> everywhere else: in the command's handler, in a domain event handler, in a
    /// commit of anything else, in a task that outlived the command or the message. So the mark goes into the
    /// transaction of the message's command and into no other.
    /// </summary>
    public static object? MarkOfTheMessage => RunningCommand.MarkOfTheMessage;

    /// <summary>
    /// Marks the service as counting its calls with <see cref="CountOutgoingCall"/>, so that a slow transaction with
    /// none is reported as one that made none. <c>AddKotoObservability</c> calls it.
    /// </summary>
    public static IServiceCollection WatchOutgoingCalls(this IServiceCollection services)
    {
        services.TryAddSingleton(OutgoingCallsWatched.Instance);
        return services;
    }
}

/// <summary>The mark of <see cref="CommandTransaction.WatchOutgoingCalls"/>: something in the service counts its calls.</summary>
public sealed class OutgoingCallsWatched
{
    internal static readonly OutgoingCallsWatched Instance = new();

    private OutgoingCallsWatched()
    {
    }
}
