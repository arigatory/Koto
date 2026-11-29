namespace Shop.WithoutKoto.Domain;

#region snippet:value-object
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    /// <summary>The longest address the shop accepts.</summary>
    public const int MaxLength = 150;

    public Email(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) throw new EmailIsRequiredException();
        if (address.Length > MaxLength) throw new EmailIsTooLongException(MaxLength);
        if (!address.Contains('@')) throw new EmailIsMalformedException();

        Address = address.Trim().ToLowerInvariant();
    }

    public string Address { get; }
}
#endregion
