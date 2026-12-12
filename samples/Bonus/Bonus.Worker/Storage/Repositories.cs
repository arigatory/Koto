using Bonus.Application.Accounts;
using Bonus.Application.Notices;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Accounts;
using Bonus.Domain.Notices;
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
    public async Task<IReadOnlyList<OverdueWithdrawal>> AwaitingSinceAsync(
        DateTimeOffset before, DateTimeOffset? requestedAfter, int take, CancellationToken ct)
    {
        var query = db.Withdrawals.AsNoTracking()
            .Where(w => w.Status == WithdrawalStatus.AwaitingPartner && w.RequestedAt < before);
        if (requestedAfter is { } after) query = query.Where(w => w.RequestedAt > after);
        return await query.OrderBy(w => w.RequestedAt).Take(take)
            .Select(w => new OverdueWithdrawal(w.Id.Value, w.AccountId.Value, w.RequestedAt)).ToListAsync(ct);
    }
}
