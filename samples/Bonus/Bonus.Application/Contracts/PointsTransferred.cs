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

/// <summary>Credit these points at the partner under the withdrawal's id. Version 1. Consumed by this service only.</summary>
public sealed record PartnerCreditRequested : IntegrationEvent
{
    public required Guid WithdrawalId { get; init; }
    public required Guid AccountId { get; init; }
    public required int Points { get; init; }
}

/// <summary>Make sure the partner holds no credit under the withdrawal's id. Version 1. Consumed by this service only.</summary>
public sealed record PartnerCreditCancelRequested : IntegrationEvent
{
    public required Guid WithdrawalId { get; init; }
}
