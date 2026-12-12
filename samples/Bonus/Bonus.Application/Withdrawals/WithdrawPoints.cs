using Koto.Domain;
using Bonus.Application.Accounts;
using Bonus.Application.Contracts;
using Bonus.Domain.Accounts;
using Bonus.Domain.Withdrawals;

namespace Bonus.Application.Withdrawals;

using Koto.Application;

/// <summary>Move points to the partner's programme. The answer is at once; the outcome is read by the id.</summary>
public sealed record WithdrawPointsCommand(Guid WithdrawalId, Guid AccountId, int Points) : ICommand;

public sealed record WithdrawalAlreadyRequested(Guid WithdrawalId)
    : Error("bonus.withdrawal.already-requested", "This withdrawal has already been requested.");

public sealed class WithdrawPointsHandler(IAccountRepository accounts, IWithdrawalRepository withdrawals, TimeProvider clock)
    : ICommandHandler<WithdrawPointsCommand>
{
    public async Task<AppResult> HandleAsync(WithdrawPointsCommand command, CancellationToken ct = default)
    {
        await accounts.LockAsync([new AccountId(command.AccountId)], ct);

        var id = new WithdrawalId(command.WithdrawalId);
        if (await withdrawals.GetByIdAsync(id, ct) is not null) return new WithdrawalAlreadyRequested(command.WithdrawalId);

        var points = Points.Create(command.Points);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.Points));

        withdrawals.Add(Withdrawal.Request(id, new AccountId(command.AccountId), points.Value, clock.GetUtcNow()));
        return AppResult.Ok;
    }
}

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

public sealed class AskThePartnerToCredit(IIntegrationEventPublisher publisher) : IDomainEventHandler<WithdrawalRequestedDomainEvent>
{
    public async Task<AppResult> HandleAsync(WithdrawalRequestedDomainEvent requested, CancellationToken ct)
    {
        await publisher.PublishAsync(new PartnerCreditRequested
        {
            WithdrawalId = requested.WithdrawalId.Value,
            AccountId = requested.AccountId.Value,
            Points = requested.Points.Count,
            OccurredAt = requested.RequestedAt,
        }, ct);
        return AppResult.Ok;
    }
}
