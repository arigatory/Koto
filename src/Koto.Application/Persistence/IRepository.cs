using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// Persistence contract for aggregate roots. Lives in the application layer — its only
/// consumers are command/query handlers; aggregates themselves never touch repositories.
/// Implementations live in the infrastructure layer, keeping the domain free of any
/// persistence concern.
/// </summary>
/// <typeparam name="TAgg">The aggregate root type.</typeparam>
/// <typeparam name="TId">The aggregate identifier type.</typeparam>
public interface IRepository<TAgg, TId>
    where TAgg : AggregateRoot<TId>
    where TId : notnull
{
    /// <summary>Returns the aggregate with the given <paramref name="id"/>, or <c>null</c> if not found.</summary>
    Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default);

    /// <summary>
    /// Registers the aggregate for insertion. The actual write happens when the
    /// Unit of Work commits (e.g. <c>DbContext.SaveChangesAsync</c>).
    /// </summary>
    void Add(TAgg aggregate);

    /// <summary>
    /// Registers the aggregate for deletion. The actual write happens when the
    /// Unit of Work commits.
    /// </summary>
    void Delete(TAgg aggregate);

    /// <summary>
    /// Locks the aggregates with these <paramref name="ids"/> until the command commits or rolls back, taking them in
    /// the order of their ids. A command that changes aggregates other commands change at the same time — a transfer
    /// from one account to another — locks them first: the commands then wait for each other in turn instead of
    /// conflicting and repeating, and opposite transfers never deadlock. Call it once, at the start of the handler,
    /// before reading any of them:
    /// <code>
    /// await accounts.LockAsync([command.From, command.To], ct);
    /// var sender = await accounts.GetByIdAsync(command.From, ct);
    /// </code>
    /// The lock waits at most two seconds in all, however many commands hold the aggregates in turn; then the attempt
    /// loses the race and <c>TransactionBehavior</c> repeats the command. An id with no stored aggregate locks nothing.
    /// </summary>
    /// <param name="ids">The aggregates to lock; their order does not matter, duplicates are ignored.</param>
    /// <param name="ct">Cancels the wait.</param>
    /// <exception cref="InvalidOperationException">Called outside the transaction of a command; called a second time
    /// in the same transaction (put every id into one call); or over an aggregate this unit of work has already read,
    /// whose version was read before the lock, so the lock would not protect it.</exception>
    /// <exception cref="NotSupportedException">The repository cannot lock: a hand-written one, or EF Core over a
    /// database other than PostgreSQL.</exception>
    Task LockAsync(IEnumerable<TId> ids, CancellationToken ct = default) =>
        throw new NotSupportedException(LockingRepositories.NotImplemented(GetType()));
}

/// <summary>What a repository that does not lock says.</summary>
internal static class LockingRepositories
{
    public static string NotImplemented(Type repository) =>
        $"{repository.Name} does not implement LockAsync. Koto's repositories do: Repository<TAgg, TId> of " +
        "Koto.Infrastructure.EFCore (PostgreSQL), MartenEventSourcedRepository and InMemoryRepository of Koto.Testing. " +
        "Derive from one of them, or implement LockAsync: lock the rows of these aggregates in the order of their ids " +
        "until the transaction of the command ends (SELECT … ORDER BY id FOR UPDATE on PostgreSQL).";
}
