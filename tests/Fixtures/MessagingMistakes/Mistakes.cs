using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.Logging;

namespace MessagingMistakes;

/// <summary>Work after the commit nobody listens to: no consumer, no contract assembly lists it.</summary>
public sealed record NobodyListens(Guid Id) : IntegrationEvent;

public sealed record HiddenlyConsumed(Guid Id) : IntegrationEvent;

public sealed record RecordGift(Guid Id) : ICommand;

/// <summary>Not public: Wolverine skips it, and its event silently has no consumer.</summary>
internal sealed class HiddenConsumer(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<HiddenlyConsumed>> logger)
    : IntegrationEventConsumerBase<HiddenlyConsumed>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(HiddenlyConsumed consumed, CancellationToken ct) => new(new RecordGift(consumed.Id));
}
