using System.Data.Common;
using System.Diagnostics;
using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// Generic EF Core repository implementation for aggregate roots. <see cref="GetByIdAsync"/> returns the aggregate
/// whole: <see cref="KotoDbContext"/> refuses a model in which a part of an aggregate would not load with its root.
/// <see cref="LockAsync"/> locks the aggregates' rows on PostgreSQL (<c>SELECT … ORDER BY key FOR UPDATE</c>).
/// </summary>
public class Repository<TAgg, TId> : IRepository<TAgg, TId>
    where TAgg : AggregateRoot<TId>
    where TId : notnull
{
    private readonly KotoDbContext _context;

    /// <summary>Initializes a new <see cref="Repository{TAgg,TId}"/> over the scope's context.</summary>
    /// <param name="context">Registered by <c>AddKotoEFCore</c>; by hand: <c>new RepositoryContext(dbContext)</c>.</param>
    public Repository(RepositoryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context.Context;
    }

    /// <inheritdoc/>
    public Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default) =>
        _context.Set<TAgg>().FindAsync([id], ct).AsTask()!;

    /// <inheritdoc/>
    public void Add(TAgg aggregate) => _context.Set<TAgg>().Add(aggregate);

    /// <inheritdoc/>
    public void Delete(TAgg aggregate) => _context.Set<TAgg>().Remove(aggregate);

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip: <c>SELECT 1 FROM "table" WHERE "key" IN (…) ORDER BY "key" FOR UPDATE</c> in the transaction of
    /// the command, between the statements of <see cref="RowLock"/>. The rows are locked in the order of the key, so two
    /// commands over the same aggregates never wait for each other in a circle. The lock waits two seconds in all,
    /// however many commands hold the rows in turn (<c>statement_timeout</c> for this statement alone, put back after
    /// it); then the attempt ends with SQLSTATE <c>55P03</c>, which <c>TransactionBehavior</c> repeats like a conflict.
    /// The two-second <c>lock_timeout</c> holds for the rest of the transaction. PostgreSQL only.
    /// </remarks>
    public async Task LockAsync(IEnumerable<TId> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var database = _context.Database;
        if (!string.Equals(database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
        {
            throw new NotSupportedException(
                $"LockAsync locks rows with SELECT … FOR UPDATE of PostgreSQL, and {typeof(TAgg).Name} is stored through " +
                $"{database.ProviderName}. On another database lock the rows yourself in a repository of your own, in the " +
                "order of their ids.");
        }

        var transaction = database.CurrentTransaction ?? throw new InvalidOperationException(
            $"LockAsync of {typeof(TAgg).Name} runs outside the transaction of a command: a lock lasts until the " +
            "transaction ends, and without one it would end with the statement. Call it in the handler of a command " +
            "(AddTransactionBehavior opens its transaction).");
        if (ReferenceEquals(_context.LockedIn, transaction))
        {
            throw new InvalidOperationException(
                $"LockAsync of {typeof(TAgg).Name} is called a second time in this transaction. The order between two calls " +
                "is not the order of the ids, so two commands could still wait for each other in a circle: put every id " +
                "into one call at the start of the handler.");
        }

        var keys = ids.Distinct().ToList();
        foreach (var id in keys)
        {
            if (_context.Set<TAgg>().Local.FindEntry(id) is not null)
            {
                throw new InvalidOperationException(
                    $"{typeof(TAgg).Name} {id} was already read in this unit of work, before LockAsync: its version was " +
                    "read before the lock, so the lock would not protect it. Lock first, then read: await " +
                    "repository.LockAsync([first, second], ct) at the start of the handler, then GetByIdAsync.");
            }
        }

        if (keys.Count == 0)
            return;

        _context.LockedIn = transaction;
        var started = Stopwatch.GetTimestamp();
        try
        {
            await database.ExecuteSqlRawAsync(LockStatement(keys.Count), Values(keys), ct).ConfigureAwait(false);
        }
        catch (DbException e) when (RowLock.RanOut(e, Stopwatch.GetElapsedTime(started)))
        {
            throw new RowLockTimeout(typeof(TAgg).Name, e);
        }
    }

    private IProperty Key =>
        _context.Model.FindEntityType(typeof(TAgg))?.FindPrimaryKey()?.Properties is [var key]
            ? key
            : throw new NotSupportedException($"LockAsync needs {typeof(TAgg).Name} mapped to a table with a single-column key.");

    private object[] Values(List<TId> keys)
    {
        var converter = Key.GetTypeMapping().Converter;
        return [.. keys.Select(id => converter is null ? id : converter.ConvertToProvider(id)!)];
    }

    // EF1002: the identifiers come from the model and are quoted; the ids are parameters.
#pragma warning disable EF1002
    private string LockStatement(int count)
    {
        var entity = Key.DeclaringType.ContainingEntityType;
        var name = entity.GetTableName()
            ?? throw new NotSupportedException($"LockAsync needs {typeof(TAgg).Name} mapped to a table.");
        var table = StoreObjectIdentifier.Table(name, entity.GetSchema());
        var sql = _context.GetService<ISqlGenerationHelper>();
        var column = sql.DelimitIdentifier(Key.GetColumnName(table)!);
        var parameters = string.Join(", ", Enumerable.Range(0, count).Select(i => "{" + i + "}"));
        return RowLock.Before +
               $"SELECT 1 FROM {sql.DelimitIdentifier(table.Name, table.Schema)} WHERE {column} IN ({parameters}) " +
               $"ORDER BY {column} FOR UPDATE" +
               RowLock.After;
    }
#pragma warning restore EF1002
}
