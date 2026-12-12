using Bonus.Application.Contracts;
using Bonus.Worker.Partner;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Subscribers;

/// <summary>The fast path of a top-up: the step is made as soon as the intent is committed. It does not look at the deadline.</summary>
public sealed class HoldAtThePartner(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PartnerHoldRequested>> logger, IPartnerProgramme partner)
    : IntegrationEventConsumerBase<PartnerHoldRequested>(dispatcher, store, logger)
{
    protected override async ValueTask<ICommandBase> ToCommandAsync(PartnerHoldRequested requested, CancellationToken ct) =>
        await partner.HoldStepAsync(requested.TopUpId, requested.AccountId, requested.Points, ct)
            ?? throw new PartnerDidNotAnswerException("top-up", requested.TopUpId);
}
