using Bonus.Application.Contracts;
using Bonus.Application.Notices;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Subscribers;

/// <summary>Keeps a notice of every transfer it hears of: one per event, however many times the event is delivered.</summary>
public sealed class NoteTheTransfer(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PointsTransferred>> logger)
    : IntegrationEventConsumerBase<PointsTransferred>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(PointsTransferred transferred, CancellationToken ct) =>
        new(new HearTheTransferCommand(transferred.TransferId, transferred.EventId));
}
