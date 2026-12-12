using Bonus.Domain.Withdrawals;

namespace Bonus.Application.Withdrawals;

using Koto.Application;

/// <summary>What the client reads by the id: awaiting-partner, cancelling, credited or refused with a reason.</summary>
public sealed record WithdrawalDto(Guid WithdrawalId, Guid AccountId, int Points, string Status, string? RefusalReason)
{
    public static WithdrawalDto Of(Withdrawal w) => new(w.Id.Value, w.AccountId.Value, w.Points, w.Status switch
    {
        WithdrawalStatus.AwaitingPartner => "awaiting-partner",
        WithdrawalStatus.Cancelling => "cancelling",
        WithdrawalStatus.Credited => "credited",
        _ => "refused",
    }, w.RefusalReason);
}

public sealed record GetWithdrawalQuery(Guid WithdrawalId) : IQuery<WithdrawalDto>;

public sealed class GetWithdrawalHandler(IWithdrawalRepository withdrawals) : IQueryHandler<GetWithdrawalQuery, WithdrawalDto>
{
    public async Task<AppResult<WithdrawalDto>> HandleAsync(GetWithdrawalQuery query, CancellationToken ct = default)
    {
        var withdrawal = await withdrawals.GetByIdAsync(new WithdrawalId(query.WithdrawalId), ct);
        if (withdrawal is null) return new WithdrawalNotFound(query.WithdrawalId);

        return WithdrawalDto.Of(withdrawal);
    }
}

/// <summary>A page of the withdrawals that wait for the partner, for the job that settles them.</summary>
public sealed record FindWaitingWithdrawalsQuery(Guid? After, int Take) : IQuery<IReadOnlyList<WaitingWithdrawal>>;

public sealed class FindWaitingWithdrawalsHandler(IWithdrawalRepository withdrawals)
    : IQueryHandler<FindWaitingWithdrawalsQuery, IReadOnlyList<WaitingWithdrawal>>
{
    public async Task<AppResult<IReadOnlyList<WaitingWithdrawal>>> HandleAsync(FindWaitingWithdrawalsQuery query, CancellationToken ct = default) =>
        AppResult<IReadOnlyList<WaitingWithdrawal>>.Success(await withdrawals.WaitingAsync(query.After, query.Take, ct));
}

/// <summary>How many withdrawals have waited for the partner past the deadline, whatever their state: a person must know.</summary>
public sealed record CountOverdueWithdrawalsQuery : IQuery<int>;

public sealed class CountOverdueWithdrawalsHandler(IWithdrawalRepository withdrawals, TimeProvider clock)
    : IQueryHandler<CountOverdueWithdrawalsQuery, int>
{
    public async Task<AppResult<int>> HandleAsync(CountOverdueWithdrawalsQuery query, CancellationToken ct = default) =>
        await withdrawals.CountWaitingSinceAsync(clock.GetUtcNow() - Withdrawal.PartnerDeadline, ct);
}
