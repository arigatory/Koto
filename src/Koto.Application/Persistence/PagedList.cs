namespace Koto.Application;

/// <summary>
/// One page of a query result with its paging metadata.
/// Return it from query handlers: <c>IQuery&lt;PagedList&lt;OrderDto&gt;&gt;</c>.
/// Materialize it from EF Core with <c>ToPagedListAsync</c> in <c>Koto.Infrastructure.EFCore</c>.
/// </summary>
/// <typeparam name="T">The type of the items on the page.</typeparam>
public sealed class PagedList<T>
{
    /// <summary>The items of this page.</summary>
    public IReadOnlyList<T> Items { get; }

    /// <summary>The page number, starting at 1.</summary>
    public int Page { get; }

    /// <summary>The page size the caller asked for.</summary>
    public int PageSize { get; }

    /// <summary>The number of items across all pages.</summary>
    public int TotalCount { get; }

    /// <summary>The number of pages.</summary>
    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling((double)TotalCount / PageSize);

    /// <summary><c>true</c> when a page follows this one.</summary>
    public bool HasNextPage => Page < TotalPages;

    /// <summary><c>true</c> when a page precedes this one.</summary>
    public bool HasPreviousPage => Page > 1;

    /// <summary>Creates a page.</summary>
    /// <exception cref="ArgumentOutOfRangeException">page &lt; 1, pageSize &lt; 1 or totalCount &lt; 0.</exception>
    public PagedList(IReadOnlyList<T> items, int page, int pageSize, int totalCount)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(totalCount);

        Items = items;
        Page = page;
        PageSize = pageSize;
        TotalCount = totalCount;
    }

    /// <summary>An empty page.</summary>
    public static PagedList<T> Empty(int page = 1, int pageSize = 20) =>
        new([], page, pageSize, 0);

    /// <summary>Projects the items of the page, keeping the paging metadata.</summary>
    public PagedList<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new PagedList<TResult>([.. Items.Select(selector)], Page, PageSize, TotalCount);
    }
}
