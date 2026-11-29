using Koto.Domain;

namespace Shop.Domain.Customers;

public sealed record CustomerId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static CustomerId New() => new(Guid.NewGuid());
}

public sealed record CustomerRegisteredDomainEvent(CustomerId CustomerId, Email Email) : DomainEvent;

/// <summary>Someone who can place orders.</summary>
public sealed class Customer : AggregateRoot<CustomerId>
{
    private Customer(CustomerId id, Email email) : base(id) => Email = email;

    public Email Email { get; }

    public static Result<Customer> Register(Email email)
    {
        #region snippet:staff-rule
        if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();
        #endregion

        var customer = new Customer(CustomerId.New(), email);
        customer.AddDomainEvent(new CustomerRegisteredDomainEvent(customer.Id, email));
        return customer;
    }
}
