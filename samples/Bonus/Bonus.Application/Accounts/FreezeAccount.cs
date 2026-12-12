using Bonus.Domain.Accounts;

namespace Bonus.Application.Accounts;

using Koto.Application;

public sealed record FreezeAccountCommand(Guid AccountId) : ICommand;

public sealed class FreezeAccountHandler(IAccountRepository accounts) : ICommandHandler<FreezeAccountCommand>
{
    public async Task<AppResult> HandleAsync(FreezeAccountCommand command, CancellationToken ct = default)
    {
        var id = new AccountId(command.AccountId);
        await accounts.LockAsync([id], ct);
        var account = await accounts.GetByIdAsync(id, ct);
        if (account is null) return new AccountNotFound(command.AccountId);

        return account.Freeze();
    }
}

public sealed record UnfreezeAccountCommand(Guid AccountId) : ICommand;

public sealed class UnfreezeAccountHandler(IAccountRepository accounts) : ICommandHandler<UnfreezeAccountCommand>
{
    public async Task<AppResult> HandleAsync(UnfreezeAccountCommand command, CancellationToken ct = default)
    {
        var id = new AccountId(command.AccountId);
        await accounts.LockAsync([id], ct);
        var account = await accounts.GetByIdAsync(id, ct);
        if (account is null) return new AccountNotFound(command.AccountId);

        return account.Unfreeze();
    }
}

public sealed record TotalBalanceQuery : IQuery<int>;

public sealed class TotalBalanceHandler(IAccountRepository accounts) : IQueryHandler<TotalBalanceQuery, int>
{
    public async Task<AppResult<int>> HandleAsync(TotalBalanceQuery query, CancellationToken ct = default) =>
        await accounts.TotalBalanceAsync(ct);
}
