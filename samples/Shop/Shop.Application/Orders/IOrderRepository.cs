using Koto.Application;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

public interface IOrderRepository : IRepository<Order, OrderId>
{
    /// <summary>One page of the orders, the newest first; <paramref name="cancelled"/> <c>null</c> finds every order.</summary>
    Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default);

    /// <summary>Every order of the customer, as the current command sees them: its own changes included.</summary>
    Task<IReadOnlyList<Order>> OfCustomerAsync(CustomerId customer, CancellationToken ct = default);
}
