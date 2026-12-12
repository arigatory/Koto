using Bonus.Application.Accounts;
using Bonus.Application.Contracts;
using Bonus.Domain.Accounts;
using Bonus.Domain.Withdrawals;

namespace Bonus.Application.Withdrawals;

using Koto.Application;

public sealed record ConfirmPartnerCreditCommand(Guid WithdrawalId) : ICommand;

public sealed class ConfirmPartnerCreditHandler(IWithdrawalRepository withdrawals) : ICommandHandler<ConfirmPartnerCreditCommand>
{
    public async Task<AppResult> HandleAsync(ConfirmPartnerCreditCommand command, CancellationToken ct = default)
    {
        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(command.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(command.WithdrawalId);

        return withdrawal.ConfirmCredit();
    }
}

/// <summary>The partner refused, or the deadline passed. The account is locked: its points come back.</summary>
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

/// <summary>A refused withdrawal leaves nothing at the partner: whatever its id may hold there is cancelled.</summary>
public sealed class CancelAtThePartner(IIntegrationEventPublisher publisher, TimeProvider clock)
    : IDomainEventHandler<WithdrawalRefusedDomainEvent>, IDomainEventHandler<CreditCameAfterRefusalDomainEvent>
{
    public Task<AppResult> HandleAsync(WithdrawalRefusedDomainEvent refused, CancellationToken ct) =>
        AskToCancel(refused.WithdrawalId, ct);

    public Task<AppResult> HandleAsync(CreditCameAfterRefusalDomainEvent late, CancellationToken ct) =>
        AskToCancel(late.WithdrawalId, ct);

    private async Task<AppResult> AskToCancel(WithdrawalId id, CancellationToken ct)
    {
        await publisher.PublishAsync(new PartnerCreditCancelRequested { WithdrawalId = id.Value, OccurredAt = clock.GetUtcNow() }, ct);
        return AppResult.Ok;
    }
}

public sealed record WithdrawalDto(Guid WithdrawalId, Guid AccountId, int Points, string Status, string? RefusalReason);

public sealed record GetWithdrawalQuery(Guid WithdrawalId) : IQuery<WithdrawalDto>;

public sealed class GetWithdrawalHandler(IWithdrawalRepository withdrawals) : IQueryHandler<GetWithdrawalQuery, WithdrawalDto>
{
    public async Task<AppResult<WithdrawalDto>> HandleAsync(GetWithdrawalQuery query, CancellationToken ct = default)
    {
        var w = await withdrawals.GetByIdAsync(new WithdrawalId(query.WithdrawalId), ct);
        if (w is null) return new WithdrawalNotFound(query.WithdrawalId);

        return new WithdrawalDto(w.Id.Value, w.AccountId.Value, w.Points, w.Status.ToString(), w.RefusalReason);
    }
}

/// <summary>Withdrawals the partner has not answered within the deadline, for the job that closes them.</summary>
public sealed record FindOverdueWithdrawalsQuery(DateTimeOffset? RequestedAfter, int Take) : IQuery<IReadOnlyList<OverdueWithdrawal>>;

public sealed class FindOverdueWithdrawalsHandler(IWithdrawalRepository withdrawals, TimeProvider clock)
    : IQueryHandler<FindOverdueWithdrawalsQuery, IReadOnlyList<OverdueWithdrawal>>
{
    public async Task<AppResult<IReadOnlyList<OverdueWithdrawal>>> HandleAsync(FindOverdueWithdrawalsQuery query, CancellationToken ct = default)
    {
        var found = await withdrawals.AwaitingSinceAsync(clock.GetUtcNow() - Withdrawal.PartnerDeadline, query.RequestedAfter, query.Take, ct);
        return AppResult<IReadOnlyList<OverdueWithdrawal>>.Success(found);
    }
}
