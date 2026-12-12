namespace Koto.Application;

/// <summary>
/// The transaction a command holds in this flow, for sensors of calls to other systems. Koto.Observability counts
/// every call of an <c>HttpClient</c> from <c>IHttpClientFactory</c> here; the warning about a slow transaction
/// (event 1102) then says how many calls the attempt made, or that it made none.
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
    /// handler or one of its domain event handlers commits while the transaction is open. Outside a command it does
    /// nothing.
    /// </summary>
    public static void EnsureTheCommandCommits() => RunningCommand.EnsureTheCommandCommits();
}
