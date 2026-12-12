using Bonus.Application.Contracts;
using Bonus.Application.Withdrawals;
using Bonus.Domain.Withdrawals;
using Bonus.Worker.Partner;
using Koto.Application;
using Koto.Infrastructure.Http;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Subscribers;

/// <summary>Calls the partner under the withdrawal's id and records what it said; while the partner is down, retries.</summary>
public sealed class CreditAtThePartner(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PartnerCreditRequested>> logger, IPartnerProgramme partner, TimeProvider clock)
    : IntegrationEventConsumerBase<PartnerCreditRequested>(dispatcher, store, logger)
{
    protected override async ValueTask<ICommandBase> ToCommandAsync(PartnerCreditRequested requested, CancellationToken ct)
    {
        var credit = await partner.CreditAsync(requested.WithdrawalId, requested.AccountId, requested.Points, ct);
        if (credit.IsSuccess) return new ConfirmPartnerCreditCommand(requested.WithdrawalId);
        if (IsRefusal(credit.Errors) || Withdrawal.DeadlineHasPassed(requested.OccurredAt, clock.GetUtcNow()))
            return new RefuseWithdrawalCommand(requested.WithdrawalId, requested.AccountId, credit.FirstError.Code);
        throw new PartnerUnavailableException(requested.WithdrawalId, credit.FirstError.Code);
    }

    private static bool IsRefusal(IReadOnlyList<Koto.Domain.Error> errors) => errors.Any(e => e is HttpErrors.ResourceConflict);
}

public sealed class PartnerUnavailableException(Guid withdrawalId, string code)
    : Exception($"The partner did not answer for withdrawal {withdrawalId}: {code}.");
