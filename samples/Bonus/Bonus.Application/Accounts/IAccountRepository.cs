using Koto.Domain;
using Bonus.Domain.Accounts;
using Koto.Application;

namespace Bonus.Application.Accounts;

public interface IAccountRepository : IRepository<Account, AccountId>
{
    Task<int> TotalBalanceAsync(CancellationToken ct);
}

public sealed record AccountNotFound(Guid AccountId) : Error("bonus.account.not-found", "There is no such account.");
