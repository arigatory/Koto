using Koto.Application;
using Shop.Domain.Customers;

namespace Shop.Application.Customers;

public interface ICustomerRepository : IRepository<Customer, CustomerId>
{
    Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default);
}
