using Microsoft.Extensions.Logging;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// Log lines of <see cref="DomainEventHandler{TEvent}"/>: the normal path is <c>Debug</c>; a skipped copy and a copy in
/// progress are <c>Information</c>; a compensation and a failed attempt are <c>Warning</c> (Wolverine retries it and logs
/// the move to the dead letter queue itself); a completion that could not be written is <c>Error</c>.
/// </summary>
internal static partial class DomainEventHandlerLog
{
    [LoggerMessage(EventId = 2101, Level = LogLevel.Debug, Message = "{Handler} handled {EventType} {EventId} with {Command}")]
    public static partial void Handled(ILogger logger, string eventType, Guid eventId, string handler, string command);

    [LoggerMessage(EventId = 2102, Level = LogLevel.Information,
        Message = "Skipped {EventType} {EventId}: {Handler} has already handled it")]
    public static partial void Duplicate(ILogger logger, string eventType, Guid eventId, string handler);

    [LoggerMessage(EventId = 2103, Level = LogLevel.Information,
        Message = "{EventType} {EventId} is being handled by another copy of {Handler}; this copy will be retried")]
    public static partial void InProgress(ILogger logger, string eventType, Guid eventId, string handler);

    [LoggerMessage(EventId = 2104, Level = LogLevel.Warning,
        Message = "{Handler}: {Command} for {EventType} {EventId} was refused with {ErrorCode}; compensated with {Compensation}")]
    public static partial void Compensated(
        ILogger logger, string eventType, Guid eventId, string handler, string command, string errorCode, string compensation);

    [LoggerMessage(EventId = 2105, Level = LogLevel.Warning, Message = "{Handler} failed on {EventType} {EventId}")]
    public static partial void Failed(ILogger logger, Exception exception, string eventType, Guid eventId, string handler);

    [LoggerMessage(EventId = 2106, Level = LogLevel.Error,
        Message = "{Handler} handled {EventType} {EventId}, but could not record it; a copy that arrives after the claim expires will be handled again")]
    public static partial void CompletionFailed(ILogger logger, Exception exception, string eventType, Guid eventId, string handler);

    [LoggerMessage(EventId = 2107, Level = LogLevel.Warning,
        Message = "{Handler} could not release its claim on {EventType} {EventId}; the next attempt of this copy takes it over")]
    public static partial void ReleaseFailed(ILogger logger, Exception exception, string eventType, Guid eventId, string handler);
}
