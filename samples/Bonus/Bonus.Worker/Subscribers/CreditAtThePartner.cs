using Bonus.Application.Contracts;
using Bonus.Worker.Partner;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Subscribers;

#region snippet:saga-consumer
/// <summary>The fast path of a withdrawal: the step is made as soon as the intent is committed. It does not look at the deadline.</summary>
public sealed class CreditAtThePartner(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PartnerCreditRequested>> logger, IPartnerProgramme partner)
    : IntegrationEventConsumerBase<PartnerCreditRequested>(dispatcher, store, logger)
{
    protected override async ValueTask<ICommandBase> ToCommandAsync(PartnerCreditRequested requested, CancellationToken ct) =>
        await partner.CreditStepAsync(requested.WithdrawalId, requested.AccountId, requested.Points, requested.Reward, ct)
            ?? throw new PartnerDidNotAnswerException("withdrawal", requested.WithdrawalId);
}
#endregion
