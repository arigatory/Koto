using Koto.Domain;
using LeakyDomain.Persistence;

namespace LeakyDomain.Domain;

/// <summary>Depends on a persistence type of the same assembly — the leak a single-project layout allows.</summary>
public sealed class Shipment : Entity<Guid>
{
    public static Shipment From(ShipmentRow row) => new() { Id = row.Id };
}
