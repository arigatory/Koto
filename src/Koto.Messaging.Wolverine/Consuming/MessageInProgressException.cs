namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Thrown by <see cref="IntegrationEventConsumerBase{TEvent}"/> when another copy of the same event is being processed
/// by the same consumer right now. The retry policy of <c>UseKotoKafka</c> retries it: by then the other copy has either
/// completed (the retry is skipped as a duplicate) or failed and released the claim (the retry does the work).
/// </summary>
public sealed class MessageInProgressException : Exception
{
    /// <summary>Creates the exception for <paramref name="consumer"/> and <paramref name="messageId"/>.</summary>
    public MessageInProgressException(string consumer, Guid messageId)
        : base($"Message {messageId} is being processed by another copy of {consumer}; it will be retried.")
    {
        Consumer = consumer;
        MessageId = messageId;
    }

    /// <summary>The consumer that holds the claim.</summary>
    public string Consumer { get; }

    /// <summary>The id of the message.</summary>
    public Guid MessageId { get; }
}
