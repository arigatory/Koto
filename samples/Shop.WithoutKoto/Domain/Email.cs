namespace Shop.WithoutKoto.Domain;

#region snippet:value-object
/// <summary>The address a customer is known by.</summary>
public sealed record Email
{
    public Email(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) throw new EmailIsRequiredException();
        if (!address.Contains('@')) throw new EmailIsMalformedException();

        Address = address.Trim().ToLowerInvariant();
    }

    public string Address { get; }

    public string Domain => Address.Split('@')[^1];

    /// <summary>The shop's own people write from the shop's domain.</summary>
    public bool BelongsToStaff => Domain == "shop.example";
}
#endregion
