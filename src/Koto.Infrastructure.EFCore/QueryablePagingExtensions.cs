using Koto.Application;
using Microsoft.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore;

/// <summary>Materialization of <see cref="PagedList{T}"/> from EF Core queries.</summary>
public static class QueryablePagingExtensions
{
    /// <summary>
    /// Runs COUNT + Skip/Take and returns the page.
    /// The query must be ordered (<c>OrderBy</c>) — otherwise the page order is undefined.
    /// </summary>
    /// <param name="query">The source (filters and ordering already applied).</param>
    /// <param name="page">Page number, starting at 1.</param>
    /// <param name="pageSize">Page size (&gt;= 1).</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<PagedList<T>> ToPagedListAsync<T>(
        this IQueryable<T> query, int page, int pageSize, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        if (totalCount == 0)
            return PagedList<T>.Empty(page, pageSize);

        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new PagedList<T>(items, page, pageSize, totalCount);
    }
}
