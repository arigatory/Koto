using Koto.Testing.Fakes;
using Shop.Application.Customers;
using Shop.Application.Orders;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Api.Infrastructure;

// Storage that lives in memory keeps the sample runnable anywhere. The repositories go through Koto's in-memory unit
// of work, so the transaction behavior commits or rolls back every command as it would on a database. A real service
// derives its context from KotoDbContext and calls AddKotoEFCore<TContext>() — the handlers stay exactly as they are.

internal sealed class InMemoryCustomers(InMemoryUnitOfWork unitOfWork)
    : InMemoryRepository<Customer, CustomerId>(unitOfWork), ICustomerRepository
{
    public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
        Task.FromResult(All.Any(customer => customer.Email == email));
}

internal sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork)
    : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository;
