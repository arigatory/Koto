using Bonus.Application.Accounts;
using Bonus.Application.Contracts;
using Bonus.Domain.Accounts;
using Bonus.Domain.Withdrawals;

namespace Bonus.Application.Withdrawals;

using Koto.Application;

#region snippet:saga-intent
/// <summary>
/// Move points to the partner's programme. The answer is at once: the withdrawal as it is now, and the outcome is read
/// by the id later. The id comes from the client, so the same request sent again gets the same withdrawal.
/// </summary>
public sealed record WithdrawPointsCommand(Guid WithdrawalId, Guid AccountId, int Points, Reward Reward) : ICommand<WithdrawalDto>;

public sealed class WithdrawPointsHandler(IAccountRepository accounts, IWithdrawalRepository withdrawals, TimeProvider clock)
    : ICommandHandler<WithdrawPointsCommand, WithdrawalDto>
{
    public async Task<AppResult<WithdrawalDto>> HandleAsync(WithdrawPointsCommand command, CancellationToken ct = default)
    {
        var accountId = new AccountId(command.AccountId);
        await accounts.LockAsync([accountId], ct);   // first: a copy of this command waits here, then finds the withdrawal

        var id = new WithdrawalId(command.WithdrawalId);
        if (await withdrawals.GetByIdAsync(id, ct) is { } earlier)
        {
            var repeat = earlier.AcceptRepeat(accountId, command.Points, command.Reward);
            return repeat.IsFailure ? repeat.Errors : WithdrawalDto.Of(earlier);
        }

        var points = Points.Create(command.Points);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.Points));

        var withdrawal = Withdrawal.Request(id, accountId, points.Value, command.Reward, clock.GetUtcNow());
        withdrawals.Add(withdrawal);
        return WithdrawalDto.Of(withdrawal);
    }
}
#endregion

#region snippet:saga-intent-handlers
/// <summary>The points leave the account: refused when frozen or short of points, and so is the withdrawal.</summary>
public sealed class DebitTheAccount(IAccountRepository accounts) : IDomainEventHandler<WithdrawalRequestedDomainEvent>
{
    public async Task<AppResult> HandleAsync(WithdrawalRequestedDomainEvent requested, CancellationToken ct)
    {
        var account = await accounts.GetByIdAsync(requested.AccountId, ct);
        if (account is null) return new AccountNotFound(requested.AccountId.Value);

        return account.Send(requested.Points);
    }
}

/// <summary>The fast path: the message leaves with the commit of the intent. The job does not depend on it.</summary>
public sealed class AskThePartnerToCredit(IIntegrationEventPublisher publisher) : IDomainEventHandler<WithdrawalRequestedDomainEvent>
{
    public async Task<AppResult> HandleAsync(WithdrawalRequestedDomainEvent requested, CancellationToken ct)
    {
        await publisher.PublishAsync(new PartnerCreditRequested
        {
            WithdrawalId = requested.WithdrawalId.Value,
            AccountId = requested.AccountId.Value,
            Points = requested.Points.Count,
            Reward = requested.Reward,
            OccurredAt = requested.RequestedAt,
        }, ct);
        return AppResult.Ok;
    }
}
#endregion
