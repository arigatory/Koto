using Microsoft.Extensions.Logging;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Log lines of the consumer base classes. Each message is <c>Debug</c>; what someone should notice is louder:
/// a skipped duplicate and a copy in progress are <c>Information</c>, a failed attempt is <c>Warning</c> (Wolverine
/// retries it and logs the move to the dead letter queue itself). The correlation id comes from the logging setup.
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
        Message = "{EventType} {EventId} is being processed by another copy of {Consumer}; this copy will be retried")]
    public static partial void InProgress(ILogger logger, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2005, Level = LogLevel.Warning, Message = "{Consumer} failed on {EventType} {EventId}")]
    public static partial void Failed(ILogger logger, Exception exception, string eventType, Guid eventId, string consumer);

    [LoggerMessage(EventId = 2011, Level = LogLevel.Debug, Message = "Handling command {CommandType}")]
    public static partial void HandlingCommand(ILogger logger, string commandType);

    [LoggerMessage(EventId = 2012, Level = LogLevel.Warning, Message = "Failed to handle command {CommandType}")]
    public static partial void CommandFailed(ILogger logger, Exception exception, string commandType);
}
