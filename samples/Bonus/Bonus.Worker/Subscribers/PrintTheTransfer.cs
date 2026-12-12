using Bonus.Application.Contracts;
using Bonus.Application.Notices;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;

namespace Bonus.Worker.Subscribers;

/// <summary>The subscriber of the brief: prints every transfer it hears of and counts it. Every 10th message fails once.</summary>
public sealed class PrintTheTransfer(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PointsTransferred>> logger)
    : IntegrationEventConsumerBase<PointsTransferred>(dispatcher, store, logger)
{
    private static long _calls;
    public static long Failures;

    protected override ValueTask<ICommandBase> ToCommandAsync(PointsTransferred transferred, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _calls) % 10 == 0)
        {
            Interlocked.Increment(ref Failures);
            throw new InvalidOperationException($"Subscriber fails on purpose on transfer {transferred.TransferId}.");
        }

        Console.WriteLine($"HEARD {transferred.TransferId} {transferred.From} -> {transferred.To}: {transferred.Points}");
        return new(new HearTheTransferCommand(transferred.TransferId, transferred.EventId));
    }
}
