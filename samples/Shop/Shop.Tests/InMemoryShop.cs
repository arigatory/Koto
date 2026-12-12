using Koto.Application;
using Koto.Testing.Fakes;
using Shop.Application.Customers;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Tests;

// The shop's repositories over storage in memory that commits like a database (Koto.Testing): a test sees what a
// commit stored, and a refused command leaves nothing behind.
#region snippet:in-memory-repository
internal sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository
{
    public Task<PagedList<Order>> FindAsync(bool? cancelled, int page, int pageSize, CancellationToken ct = default)
    {
        var found = Where(order => cancelled is null || order.IsCancelled == cancelled).OrderByDescending(order => order.PlacedAt).ToList();
        return Task.FromResult(new PagedList<Order>([.. found.Skip((page - 1) * pageSize).Take(pageSize)], page, pageSize, found.Count));
    }
}
#endregion

internal sealed class InMemoryCustomers(InMemoryUnitOfWork unitOfWork)
    : InMemoryRepository<Customer, CustomerId>(unitOfWork), ICustomerRepository
{
    public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
        Task.FromResult(Where(customer => customer.Email == email).Any());
}
