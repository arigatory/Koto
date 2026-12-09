using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// Generic EF Core repository implementation for aggregate roots. <see cref="GetByIdAsync"/> returns the aggregate
/// whole: <see cref="KotoDbContext"/> refuses a model in which a part of an aggregate would not load with its root.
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
}
