using Bonus.Application.Accounts;
using Bonus.Application.Contracts;
using Bonus.Domain.Accounts;
using Bonus.Domain.TopUps;

namespace Bonus.Application.TopUps;

using Koto.Application;

/// <summary>
/// Bring points from the member's balance at the partner. The answer is at once: the top-up as it is now, and the
/// outcome is read by the id later. The id comes from the client, so the same request sent again gets the same top-up.
/// </summary>
public sealed record TopUpPointsCommand(Guid TopUpId, Guid AccountId, int Points) : ICommand<TopUpDto>;

public sealed class TopUpPointsHandler(IAccountRepository accounts, ITopUpRepository topUps, TimeProvider clock)
    : ICommandHandler<TopUpPointsCommand, TopUpDto>
{
    public async Task<AppResult<TopUpDto>> HandleAsync(TopUpPointsCommand command, CancellationToken ct = default)
    {
        var accountId = new AccountId(command.AccountId);
        await accounts.LockAsync([accountId], ct);   // first: a copy of this command waits here, then finds the top-up

        var id = new TopUpId(command.TopUpId);
        if (await topUps.GetByIdAsync(id, ct) is { } earlier)
        {
            var repeat = earlier.AcceptRepeat(accountId, command.Points);
            return repeat.IsFailure ? repeat.Errors : TopUpDto.Of(earlier);
        }

        var account = await accounts.GetByIdAsync(accountId, ct);
        if (account is null) return new AccountNotFound(command.AccountId);

        var points = Points.Create(command.Points);
        if (points.IsFailure) return points.Errors.ForField(nameof(command.Points));

        var topUp = TopUp.Request(id, account, points.Value, clock.GetUtcNow());
        if (topUp.IsFailure) return topUp.Errors;

        topUps.Add(topUp.Value);
        return TopUpDto.Of(topUp.Value);
    }
}

/// <summary>The fast path: the message leaves with the commit of the intent. The job does not depend on it.</summary>
public sealed class AskThePartnerToHold(IIntegrationEventPublisher publisher) : IDomainEventHandler<TopUpRequestedDomainEvent>
{
    public async Task<AppResult> HandleAsync(TopUpRequestedDomainEvent requested, CancellationToken ct)
    {
        await publisher.PublishAsync(new PartnerHoldRequested
        {
            TopUpId = requested.TopUpId.Value,
            AccountId = requested.AccountId.Value,
            Points = requested.Points.Count,
            OccurredAt = requested.RequestedAt,
        }, ct);
        return AppResult.Ok;
    }
}
