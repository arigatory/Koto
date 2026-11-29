using Koto.Domain;

namespace Shop.Domain.Customers;

#region snippet:value-object
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    private Email(string address) => Address = address;

    public string Address { get; }

    public string Domain => Address.Split('@')[^1];

    /// <summary>The shop's own people write from the shop's domain.</summary>
    public bool BelongsToStaff => Domain == "shop.example";

    public static Result<Email> Create(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return new EmailIsRequired();
        if (!address.Contains('@')) return new EmailIsMalformed();

        return new Email(address.Trim().ToLowerInvariant());
    }
}
#endregion
