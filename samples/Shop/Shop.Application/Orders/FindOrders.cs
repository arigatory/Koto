using FluentValidation;
using Koto.Application;

namespace Shop.Application.Orders;

/// <summary>Finds orders page by page, the newest first; <c>Status</c> left out finds every order.</summary>
public sealed record FindOrdersQuery(OrderStatus? Status, int Page, int PageSize) : IQuery<PagedList<OrderDto>>;

public enum OrderStatus
{
    Placed,
    Cancelled,
}

// Paging never reaches the domain, so its rules are the request's own. A page left out is answered by binding
// (the type says it is required); this validator holds the limits.
#region snippet:validator
public sealed class FindOrdersValidator : AbstractValidator<FindOrdersQuery>
{
    public const int MaxPageSize = 100;

    public FindOrdersValidator()
    {
        RuleFor(query => query.Page).GreaterThanOrEqualTo(1);
        RuleFor(query => query.PageSize).InclusiveBetween(1, MaxPageSize);
    }
}
#endregion

public sealed class FindOrdersHandler(IOrderRepository orders) : IQueryHandler<FindOrdersQuery, PagedList<OrderDto>>
{
    public async Task<AppResult<PagedList<OrderDto>>> HandleAsync(FindOrdersQuery query, CancellationToken ct = default)
    {
        var cancelled = query.Status is null ? (bool?)null : query.Status == OrderStatus.Cancelled;
        var page = await orders.FindAsync(cancelled, query.Page, query.PageSize, ct);
        return page.Map(OrderDto.From);
    }
}
