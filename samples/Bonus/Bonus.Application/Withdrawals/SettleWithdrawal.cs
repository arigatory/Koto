using Bonus.Application.Accounts;
using Bonus.Domain.Accounts;
using Bonus.Domain.Withdrawals;

namespace Bonus.Application.Withdrawals;

using Koto.Application;

// The outcomes of a withdrawal. Each is idempotent by the state of the aggregate: a repeat or a late answer changes nothing.

#region snippet:saga-outcomes
/// <summary>The partner credited the points.</summary>
public sealed record ConfirmCreditCommand(Guid WithdrawalId) : ICommand;

public sealed class ConfirmCreditHandler(IWithdrawalRepository withdrawals) : ICommandHandler<ConfirmCreditCommand>
{
    public async Task<AppResult> HandleAsync(ConfirmCreditCommand command, CancellationToken ct = default)
    {
        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(command.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(command.WithdrawalId);

        return withdrawal.ConfirmCredit();
    }
}

/// <summary>The partner refused with a code of its own. The account is locked: its points come back.</summary>
public sealed record RefuseWithdrawalCommand(Guid WithdrawalId, Guid AccountId, string Reason) : ICommand;

public sealed class RefuseWithdrawalHandler(IAccountRepository accounts, IWithdrawalRepository withdrawals)
    : ICommandHandler<RefuseWithdrawalCommand>
{
    public async Task<AppResult> HandleAsync(RefuseWithdrawalCommand command, CancellationToken ct = default)
    {
        await accounts.LockAsync([new AccountId(command.AccountId)], ct);

        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(command.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(command.WithdrawalId);

        return withdrawal.Refuse(command.Reason);
    }
}

/// <summary>The deadline of a withdrawal the partner can cancel. Nothing comes back yet.</summary>
public sealed record StartCancellingCommand(Guid WithdrawalId) : ICommand;

public sealed class StartCancellingHandler(IWithdrawalRepository withdrawals) : ICommandHandler<StartCancellingCommand>
{
    public async Task<AppResult> HandleAsync(StartCancellingCommand command, CancellationToken ct = default)
    {
        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(command.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(command.WithdrawalId);

        return withdrawal.StartCancelling();
    }
}

#region snippet:saga-outcome-cancel
/// <summary>The partner confirmed the cancellation. The account is locked: only now do its points come back.</summary>
public sealed record ConfirmCancelCommand(Guid WithdrawalId, Guid AccountId) : ICommand;

public sealed class ConfirmCancelHandler(IAccountRepository accounts, IWithdrawalRepository withdrawals)
    : ICommandHandler<ConfirmCancelCommand>
{
    public async Task<AppResult> HandleAsync(ConfirmCancelCommand command, CancellationToken ct = default)
    {
        await accounts.LockAsync([new AccountId(command.AccountId)], ct);

        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(command.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(command.WithdrawalId);

        return withdrawal.ConfirmCancel();
    }
}
#endregion

/// <summary>The partner rejected the cancellation: the withdrawal ends as credited.</summary>
public sealed record RejectCancelCommand(Guid WithdrawalId) : ICommand;

public sealed class RejectCancelHandler(IWithdrawalRepository withdrawals) : ICommandHandler<RejectCancelCommand>
{
    public async Task<AppResult> HandleAsync(RejectCancelCommand command, CancellationToken ct = default)
    {
        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(command.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(command.WithdrawalId);

        return withdrawal.RejectCancel();
    }
}

public sealed class ReturnThePoints(IAccountRepository accounts) : IDomainEventHandler<WithdrawalRefusedDomainEvent>
{
    public async Task<AppResult> HandleAsync(WithdrawalRefusedDomainEvent refused, CancellationToken ct)
    {
        var account = await accounts.GetByIdAsync(refused.AccountId, ct);
        if (account is null) return new AccountNotFound(refused.AccountId.Value);

        var points = Points.Create(refused.Points);
        if (points.IsFailure) return points.Errors;

        account.TakeBack(points.Value);
        return AppResult.Ok;
    }
}
#endregion
