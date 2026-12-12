using Microsoft.Extensions.Logging;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Log lines of the consumer base classes. Each message is <c>Debug</c>; what someone should notice is louder:
/// a skipped duplicate is <c>Information</c>, trouble with the deduplication state is <c>Warning</c> or <c>Error</c>.
/// A failed attempt of an event consumer is logged once, by the consumer: an exception at <c>Error</c>, a command that
/// did not answer yet at <c>Warning</c> without a stack trace (Wolverine logs the attempt at <c>Debug</c>,
/// <see cref="ConsumerFailureLog"/>). The correlation id comes from the logging setup.
/// </summary>
internal static partial class ConsumerLog
{
    [LoggerMessage(EventId = 2001, Level = LogLevel.Debug, Message = "Handling {EventType} {EventId} in {Consumer}")]
    public static partial void Handling(ILogger logger, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Debug, Message = "Handled {EventType} {EventId} in {Consumer}")]
    public static partial void Handled(ILogger logger, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Information,
        Message = "Skipped {EventType} {EventId}: {Consumer} has already processed it")]
    public static partial void Duplicate(ILogger logger, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Information,
        Message = "{EventType} {EventId} is still being processed by another copy of {Consumer}; this copy comes back later")]
    public static partial void InProgress(ILogger logger, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Debug,
        Message = "{EventType} {EventId} is being processed by another copy of {Consumer}; waiting for its outcome")]
    public static partial void Waiting(ILogger logger, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2007, Level = LogLevel.Warning,
        Message = "{Consumer} processed {EventType} {EventId}, but marking it processed failed (attempt {Attempt}); trying again")]
    public static partial void CompletionRetried(ILogger logger, Exception exception, string eventType, Guid eventId, string consumer, int attempt);

    [LoggerMessage(EventId = 2008, Level = LogLevel.Error,
        Message = "{Consumer} processed {EventType} {EventId}, but could not mark it processed; a copy that arrives after its claim expires will be processed again")]
    public static partial void CompletionFailed(ILogger logger, Exception exception, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2009, Level = LogLevel.Warning,
        Message = "{Consumer} failed on {EventType} {EventId} and could not release its claim; other copies wait until it expires")]
    public static partial void ReleaseFailed(ILogger logger, Exception exception, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2010, Level = LogLevel.Warning,
        Message = "{Consumer} could not renew its claim on {EventType} {EventId}; another copy may take the event over when the claim expires")]
    public static partial void RenewalFailed(ILogger logger, Exception exception, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Warning,
        Message = "{Consumer} consumed {EventType} {EventId}, and its command refused with {Codes}")]
    public static partial void Refused(ILogger logger, string eventType, Guid eventId, string consumer, string codes);

    [LoggerMessage(EventId = 2013, Level = LogLevel.Warning,
        Message = "{Consumer}: the command for {EventType} {EventId} has not answered yet ({Codes}), attempt {Attempt}; the event will be retried")]
    public static partial void NotAnsweredYet(ILogger logger, string eventType, Guid eventId, string consumer, string codes, int attempt);

    // What follows a failed attempt is the retry policy's word (a service may have a rule of its own for an exception
    // type, Discard included): 2014 and 2015 name the default and promise nothing.
    [LoggerMessage(EventId = 2014, Level = LogLevel.Error,
        Message = "{Consumer} failed on {EventType} {EventId}, attempt {Attempt}; the retry policy decides what follows: by default the event is retried, then moved to the dead letter queue")]
    public static partial void Failed(ILogger logger, Exception exception, string eventType, Guid eventId, string consumer, int attempt);

    [LoggerMessage(EventId = 2015, Level = LogLevel.Debug,
        Message = "{Consumer} failed on {EventType} {EventId}, attempt {Attempt}: the command's exception is in the log of LoggingBehavior; the retry policy decides what follows: by default the event is retried, then moved to the dead letter queue")]
    public static partial void FailedInTheCommand(ILogger logger, string eventType, Guid eventId, string consumer, int attempt);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Debug, Message = "Handling command {CommandType}")]
    public static partial void HandlingCommand(ILogger logger, string commandType);
}
