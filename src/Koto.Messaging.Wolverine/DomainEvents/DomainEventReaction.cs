using System.Data.Common;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// The reaction of a <see cref="DomainEventHandler{TEvent}"/> as one command (ADR-036): <see cref="TransactionBehavior{TRequest,TResponse}"/>
/// opens the unit of work around it, the handler's command joins that transaction, and the mark "handled" is written in
/// the same transaction before the commit. The answer says whether the mark went in (<c>false</c>: no transaction the
/// store can write in — the caller completes after the commit).
/// </summary>
internal sealed record DomainEventReaction(ICommand Command, string Handler, Guid EventId, Guid Holder) : ICommand<bool>;

// KOTO006: ADR-036 nests a command here; ADR-040 removes this file (fix/rv3-events-one-road).
#pragma warning disable KOTO006
/// <summary>Runs a <see cref="DomainEventReaction"/>: the command, then the mark in the unit of work's transaction.</summary>
internal sealed class DomainEventReactionHandler(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, IEnumerable<IUnitOfWork> unitsOfWork)
    : ICommandHandler<DomainEventReaction, bool>
{
    private readonly IUnitOfWork? _unitOfWork = unitsOfWork.LastOrDefault();

    public async Task<AppResult<bool>> HandleAsync(DomainEventReaction reaction, CancellationToken ct = default)
    {
        // A nested command: it joins the transaction the pipeline opened for this reaction.
        var result = await dispatcher.SendAsync(reaction.Command, ct).ConfigureAwait(false);
        if (result.IsFailure)
            return AppResult<bool>.Failure(result.Errors);

        // A claim another copy took over throws here, and the reaction rolls back with the mark.
        return _unitOfWork?.CurrentTransaction is DbTransaction transaction
            && await store.TryCompleteInTransactionAsync(
                reaction.Handler, reaction.EventId, reaction.Holder, transaction, ct).ConfigureAwait(false);
    }
}
#pragma warning restore KOTO006
