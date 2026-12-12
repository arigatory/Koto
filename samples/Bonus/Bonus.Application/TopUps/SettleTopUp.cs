using Bonus.Application.Accounts;
using Bonus.Domain.Accounts;
using Bonus.Domain.TopUps;

namespace Bonus.Application.TopUps;

using Koto.Application;

// The outcomes of a top-up. Each is idempotent by the state of the aggregate: a repeat or a late answer changes nothing.

/// <summary>The partner holds the points. The account is locked: the points arrive.</summary>
public sealed record ConfirmHoldCommand(Guid TopUpId, Guid AccountId) : ICommand;

public sealed class ConfirmHoldHandler(IAccountRepository accounts, ITopUpRepository topUps) : ICommandHandler<ConfirmHoldCommand>
{
    public async Task<AppResult> HandleAsync(ConfirmHoldCommand command, CancellationToken ct = default)
    {
        await accounts.LockAsync([new AccountId(command.AccountId)], ct);

        var topUp = await topUps.GetByIdAsync(new TopUpId(command.TopUpId), ct);
        if (topUp is null) return new TopUpNotFound(command.TopUpId);

        return topUp.ConfirmHold();
    }
}

public sealed class CreditTheAccount(IAccountRepository accounts) : IDomainEventHandler<TopUpCreditedDomainEvent>
{
    public async Task<AppResult> HandleAsync(TopUpCreditedDomainEvent credited, CancellationToken ct)
    {
        var account = await accounts.GetByIdAsync(credited.AccountId, ct);
        if (account is null) return new AccountNotFound(credited.AccountId.Value);

        var points = Points.Create(credited.Points);
        if (points.IsFailure) return points.Errors;

        account.Accept(points.Value);
        return AppResult.Ok;
    }
}

/// <summary>The partner refused with a code of its own: it holds nothing.</summary>
public sealed record RefuseTopUpCommand(Guid TopUpId, string Reason) : ICommand;

public sealed class RefuseTopUpHandler(ITopUpRepository topUps) : ICommandHandler<RefuseTopUpCommand>
{
    public async Task<AppResult> HandleAsync(RefuseTopUpCommand command, CancellationToken ct = default)
    {
        var topUp = await topUps.GetByIdAsync(new TopUpId(command.TopUpId), ct);
        if (topUp is null) return new TopUpNotFound(command.TopUpId);

        return topUp.Refuse(command.Reason);
    }
}

/// <summary>The deadline of a top-up: refused at once, the release of the hold is pending.</summary>
public sealed record ExpireTopUpCommand(Guid TopUpId) : ICommand;

public sealed class ExpireTopUpHandler(ITopUpRepository topUps) : ICommandHandler<ExpireTopUpCommand>
{
    public async Task<AppResult> HandleAsync(ExpireTopUpCommand command, CancellationToken ct = default)
    {
        var topUp = await topUps.GetByIdAsync(new TopUpId(command.TopUpId), ct);
        if (topUp is null) return new TopUpNotFound(command.TopUpId);

        return topUp.Expire();
    }
}

/// <summary>The partner confirmed the release of the hold.</summary>
public sealed record ConfirmReleaseCommand(Guid TopUpId) : ICommand;

public sealed class ConfirmReleaseHandler(ITopUpRepository topUps) : ICommandHandler<ConfirmReleaseCommand>
{
    public async Task<AppResult> HandleAsync(ConfirmReleaseCommand command, CancellationToken ct = default)
    {
        var topUp = await topUps.GetByIdAsync(new TopUpId(command.TopUpId), ct);
        if (topUp is null) return new TopUpNotFound(command.TopUpId);

        return topUp.ConfirmRelease();
    }
}
