using Koto.Application;
using Marten;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// The sensor at the point of the write (ADR-042), on every session of the store: a session saved in the flow of a
/// Wolverine handler, outside the transaction of a command that handler sent, throws before Marten writes anything
/// (<see cref="WolverineHandlerFlow"/>). Whether the handler got the session from the container, through a service
/// built by a factory, or opened it from <see cref="IDocumentStore"/> makes no difference. Marten skips a save without
/// work, listeners and all: then there is nothing to refuse.
/// </summary>
internal sealed class WolverineHandlerSaves : DocumentSessionListenerBase
{
    public static readonly WolverineHandlerSaves Refused = new();

    public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        WolverineHandlerFlow.EnsureACommandWrites(typeof(IDocumentSession));
        return Task.CompletedTask;
    }
}
