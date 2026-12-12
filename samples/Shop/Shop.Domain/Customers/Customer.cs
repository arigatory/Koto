using Koto.Domain;

namespace Shop.Domain.Customers;

public sealed record CustomerId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static CustomerId New() => new(Guid.NewGuid());
}

[NoHandler] // nothing in the shop reacts to a registration yet
public sealed record CustomerRegisteredDomainEvent(CustomerId CustomerId, Email Email) : DomainEvent;

/// <summary>Someone who can place orders.</summary>
public sealed class Customer : AggregateRoot<CustomerId>
{
    /// <summary>A customer may have this many orders open at a time.</summary>
    public const int MaxOpenOrders = 3;

    private Customer(CustomerId id, Email email) : base(id) => Email = email;

    public Email Email { get; }

    public int OpenOrders { get; private set; }

    public static Result<Customer> Register(Email email)
    {
        #region snippet:staff-rule
        if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();
        #endregion

        var customer = new Customer(CustomerId.New(), email);
        customer.AddDomainEvent(new CustomerRegisteredDomainEvent(customer.Id, email));
        return customer;
    }

    public Result TakeOrder()
    {
        if (OpenOrders >= MaxOpenOrders) return new CustomerHasTooManyOpenOrders(MaxOpenOrders);

        OpenOrders++;
        return Result.Ok;
    }

    public void ReleaseOrder() => OpenOrders--;
}
