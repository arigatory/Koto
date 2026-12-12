using Koto.Application;

namespace Bonus.Application.Contracts;

/// <summary>Points moved between two accounts. Version 1.</summary>
public sealed record PointsTransferred : IntegrationEvent
{
    public required Guid TransferId { get; init; }
    public required Guid From { get; init; }
    public required Guid To { get; init; }
    public required int Points { get; init; }

    protected override string? PartitionKey => TransferId.ToString();
}
