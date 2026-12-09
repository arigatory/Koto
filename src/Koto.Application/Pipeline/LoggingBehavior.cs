using System.Diagnostics;
using Koto.Domain;
using Microsoft.Extensions.Logging;

namespace Koto.Application;

/// <summary>
/// Pipeline behavior that logs every command and query: the start and a successful end at <c>Debug</c>,
/// a failed result at <c>Information</c> with the code of the first error, an exception at <c>Error</c>.
/// The correlation id is added by the logging setup (<c>AddKotoObservability</c>), not by each line.
/// </summary>
/// <typeparam name="TRequest">The command or query type.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
public sealed class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
{
    private static readonly string _name = typeof(TRequest).Name;

    private readonly ILogger<LoggingBehavior<TRequest, TResponse>> _logger;

    /// <summary>Initializes the behavior with the provided logger.</summary>
    public LoggingBehavior(ILogger<LoggingBehavior<TRequest, TResponse>> logger) => _logger = logger;

    /// <inheritdoc/>
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        LoggingBehaviorLog.Handling(_logger, _name);
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            var response = await next().ConfigureAwait(false);
            var elapsed = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;

            if (response is IResultBase { IsFailure: true } failed)
                LoggingBehaviorLog.Failed(_logger, _name, failed.Errors[0].Code, failed.Errors.Count, elapsed);
            else
                LoggingBehaviorLog.Handled(_logger, _name, elapsed);

            return response;
        }
        catch (Exception ex)
        {
            LoggingBehaviorLog.Error(_logger, ex, _name, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
            throw;
        }
    }
}

internal static partial class LoggingBehaviorLog
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Debug, Message = "Handling {Request}")]
    public static partial void Handling(ILogger logger, string request);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Debug, Message = "Handled {Request} in {ElapsedMs} ms")]
    public static partial void Handled(ILogger logger, string request, long elapsedMs);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Information,
        Message = "{Request} failed with {ErrorCode} ({ErrorCount} error(s)) in {ElapsedMs} ms")]
    public static partial void Failed(ILogger logger, string request, string errorCode, int errorCount, long elapsedMs);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Error, Message = "Error handling {Request} after {ElapsedMs} ms")]
    public static partial void Error(ILogger logger, Exception exception, string request, long elapsedMs);
}
