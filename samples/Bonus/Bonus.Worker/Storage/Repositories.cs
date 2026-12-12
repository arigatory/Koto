using Bonus.Application.Accounts;
using Bonus.Application.Notices;
using Bonus.Application.TopUps;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Accounts;
using Bonus.Domain.Notices;
using Bonus.Domain.TopUps;
using Bonus.Domain.Transfers;
using Bonus.Domain.Withdrawals;
using Koto.Infrastructure.EFCore;
using Microsoft.EntityFrameworkCore;

namespace Bonus.Worker.Storage;

public sealed class AccountRepository(RepositoryContext context, BonusDb db) : Repository<Account, AccountId>(context), IAccountRepository
{
    public Task<int> TotalBalanceAsync(CancellationToken ct) => db.Accounts.SumAsync(a => a.Balance, ct);
}

public sealed class TransferRepository(RepositoryContext context) : Repository<Transfer, TransferId>(context), ITransferRepository;

public sealed class TransferNoticeRepository(RepositoryContext context)
    : Repository<TransferNotice, TransferNoticeId>(context), ITransferNoticeRepository;

public sealed class WithdrawalRepository(RepositoryContext context, BonusDb db) : Repository<Withdrawal, WithdrawalId>(context), IWithdrawalRepository
{
    private IQueryable<Withdrawal> Waiting => db.Withdrawals.AsNoTracking()
        .Where(w => w.Status == WithdrawalStatus.AwaitingPartner || w.Status == WithdrawalStatus.Cancelling);

    // The page is cut by the id, a unique key: a key with ties would skip a withdrawal.
    public async Task<IReadOnlyList<WaitingWithdrawal>> WaitingAsync(Guid? after, int take, CancellationToken ct)
    {
        var waiting = Waiting;
        if (after is { } last)
        {
            var lastId = new WithdrawalId(last);
            waiting = waiting.Where(w => w.Id.CompareTo(lastId) > 0);
        }

        return await waiting.OrderBy(w => w.Id).Take(take)
            .Select(w => new WaitingWithdrawal(w.Id.Value, w.AccountId.Value, w.Points, w.Reward, w.Status, w.RequestedAt))
            .ToListAsync(ct);
    }

    public Task<int> CountWaitingSinceAsync(DateTimeOffset before, CancellationToken ct) =>
        Waiting.CountAsync(w => w.RequestedAt < before, ct);
}

public sealed class TopUpRepository(RepositoryContext context, BonusDb db) : Repository<TopUp, TopUpId>(context), ITopUpRepository
{
    private IQueryable<TopUp> Waiting => db.TopUps.AsNoTracking()
        .Where(t => t.Status == TopUpStatus.AwaitingHold || t.ReleasePending);

    public async Task<IReadOnlyList<WaitingTopUp>> WaitingAsync(Guid? after, int take, CancellationToken ct)
    {
        var waiting = Waiting;
        if (after is { } last)
        {
            var lastId = new TopUpId(last);
            waiting = waiting.Where(t => t.Id.CompareTo(lastId) > 0);
        }

        return await waiting.OrderBy(t => t.Id).Take(take)
            .Select(t => new WaitingTopUp(t.Id.Value, t.AccountId.Value, t.Points, t.ReleasePending, t.RequestedAt))
            .ToListAsync(ct);
    }

    public Task<int> CountWaitingSinceAsync(DateTimeOffset before, CancellationToken ct) =>
        Waiting.CountAsync(t => t.RequestedAt < before, ct);
}
