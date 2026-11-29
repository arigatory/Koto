using Koto.Domain;

namespace Shop.Domain.Customers;

#region snippet:value-object
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    /// <summary>The longest address the shop accepts.</summary>
    public const int MaxLength = 150;

    private Email(string address) => Address = address;

    public string Address { get; }

    public static Result<Email> Create(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return new EmailIsRequired();
        if (address.Length > MaxLength) return new EmailIsTooLong(MaxLength);
        if (!address.Contains('@')) return new EmailIsMalformed();

        return new Email(address.Trim().ToLowerInvariant());
    }
}
#endregion
