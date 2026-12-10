namespace Koto.Application;

/// <summary>
/// Abstraction for database transaction management. Implemented by the infrastructure layer
/// (e.g. <c>Koto.Infrastructure.EFCore</c>). Used by <see cref="TransactionBehavior{TRequest,TResponse}"/>.
/// </summary>
public interface IUnitOfWork
{
    /// <summary>
    /// Whether a transaction opened by this unit of work is currently active.
    /// <see cref="TransactionBehavior{TRequest,TResponse}"/> uses this to make nested command
    /// dispatch join the ambient transaction instead of opening a second one.
    /// Defaults to <c>false</c> so existing implementations keep compiling (they simply
    /// never report an ambient transaction).
    /// </summary>
    bool HasActiveTransaction => false;

    /// <summary>
    /// The storage's own object for the open transaction of this unit of work — a
    /// <c>System.Data.Common.DbTransaction</c> for a relational store — or <c>null</c> when there is none or the store
    /// does not hand it out. Infrastructure that must write in the same transaction as the command reads it (ADR-036:
    /// the mark "this domain event is handled" commits with the reaction). Typed as <see cref="object"/> because the
    /// application layer knows no storage types.
    /// </summary>
    object? CurrentTransaction => null;

    /// <summary>Begins a new database transaction.</summary>
    Task BeginTransactionAsync(CancellationToken ct = default);

    /// <summary>Commits the current transaction.</summary>
    Task CommitAsync(CancellationToken ct = default);

    /// <summary>Rolls back the current transaction.</summary>
    Task RollbackAsync(CancellationToken ct = default);
}
