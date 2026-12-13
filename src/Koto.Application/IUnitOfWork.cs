namespace Koto.Application;

/// <summary>
/// The transaction of a command (ADR-035, ADR-042): the only thing in a Koto service that commits. Implemented by the
/// storage packages (<c>EfCoreUnitOfWork</c>, <c>MartenUnitOfWork</c>); <see cref="TransactionBehavior{TRequest,TResponse}"/>
/// opens it before the handler, commits a success and rolls back a failure.
/// <para>
/// A commit hands the raised domain events to their handlers inside the open transaction
/// (<see cref="DomainEventDispatcher"/>, ADR-040), refreshes the read models the command asked for
/// (<see cref="IReadModels"/>, ADR-045), lets every <see cref="ICommitParticipant"/> write, puts the integration
/// events into the outbox and commits: all of it or nothing.
/// </para>
/// </summary>
public interface IUnitOfWork
{
    /// <summary>Begins the transaction of the command.</summary>
    Task BeginTransactionAsync(CancellationToken ct = default);

    /// <summary>Handles the raised domain events and commits the transaction (opening one if none is open).</summary>
    /// <exception cref="DomainEventRefusedException">A domain event handler refused; nothing was committed.</exception>
    /// <exception cref="ReadModelRefusedException">A projection of a read model refused; nothing was committed.</exception>
    Task CommitAsync(CancellationToken ct = default);

    /// <summary>Rolls back the transaction and forgets what the attempt left in memory.</summary>
    Task RollbackAsync(CancellationToken ct = default);
}

/// <summary>
/// Writes something in the transaction of a committing command, right before it commits, after the domain events are
/// handled (ADR-042). <c>Koto.Messaging.Wolverine</c> writes the mark "this integration event is consumed" this way,
/// so the mark and the work of the consumer's command commit together or not at all. Registered as a singleton; a
/// participant that has nothing to write for the current flow returns at once.
/// </summary>
public interface ICommitParticipant
{
    /// <summary>
    /// Writes in <paramref name="transaction"/>: the storage's open transaction, a
    /// <c>System.Data.Common.DbTransaction</c> for EF Core and Marten. May run again for a repeated commit, so the write
    /// must be one that can be repeated.
    /// </summary>
    Task BeforeCommitAsync(object transaction, CancellationToken ct);
}
