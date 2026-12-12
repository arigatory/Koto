using Bonus.Domain.Withdrawals;
using Koto.Application;
using Koto.Domain;

namespace Bonus.Application.Withdrawals;

public interface IWithdrawalRepository : IRepository<Withdrawal, WithdrawalId>
{
    /// <summary>
    /// A page of the withdrawals that wait for the partner (awaiting or cancelling), in the order of their ids, after
    /// the id <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<WaitingWithdrawal>> WaitingAsync(Guid? after, int take, CancellationToken ct);

    /// <summary>How many withdrawals requested before <paramref name="before"/> still wait for the partner.</summary>
    Task<int> CountWaitingSinceAsync(DateTimeOffset before, CancellationToken ct);
}

/// <summary>A withdrawal that waits for the partner, as the job reads it.</summary>
public sealed record WaitingWithdrawal(
    Guid WithdrawalId, Guid AccountId, int Points, Reward Reward, WithdrawalStatus Status, DateTimeOffset RequestedAt);

public sealed record WithdrawalNotFound(Guid WithdrawalId)
    : Error("bonus.withdrawal.not-found", "There is no such withdrawal.");
