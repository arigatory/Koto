using Bonus.Domain.Withdrawals;
using Koto.Application;

namespace Bonus.Application.Contracts;

/// <summary>Credit these points at the partner under the withdrawal's id. Version 1. Consumed by this service only.</summary>
public sealed record PartnerCreditRequested : IntegrationEvent
{
    public required Guid WithdrawalId { get; init; }
    public required Guid AccountId { get; init; }
    public required int Points { get; init; }
    public required Reward Reward { get; init; }
}

/// <summary>Set these points of the member aside at the partner under the top-up's id. Version 1. Consumed by this service only.</summary>
public sealed record PartnerHoldRequested : IntegrationEvent
{
    public required Guid TopUpId { get; init; }
    public required Guid AccountId { get; init; }
    public required int Points { get; init; }
}
