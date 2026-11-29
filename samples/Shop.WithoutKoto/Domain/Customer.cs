namespace Shop.WithoutKoto.Domain;

/// <summary>Someone who can place orders.</summary>
public sealed class Customer
{
    public Customer(Email email)
    {
        #region snippet:staff-rule
        if (email.BelongsToStaff) throw new StaffCannotRegisterAsCustomersException();
        #endregion

        Email = email;
    }

    public Guid Id { get; } = Guid.NewGuid();

    public Email Email { get; }
}
