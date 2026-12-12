using Koto.Domain;
using Bonus.Domain.Withdrawals;
using Koto.Application;

namespace Bonus.Application.Withdrawals;

public interface IWithdrawalRepository : IRepository<Withdrawal, WithdrawalId>
{
    /// <summary>Withdrawals still waiting for the partner, requested before <paramref name="before"/>, oldest first.</summary>
    Task<IReadOnlyList<OverdueWithdrawal>> AwaitingSinceAsync(DateTimeOffset before, DateTimeOffset? requestedAfter, int take, CancellationToken ct);
}

public sealed record OverdueWithdrawal(Guid WithdrawalId, Guid AccountId, DateTimeOffset RequestedAt);

public sealed record WithdrawalNotFound(Guid WithdrawalId)
    : Error("bonus.withdrawal.not-found", "There is no such withdrawal.");
