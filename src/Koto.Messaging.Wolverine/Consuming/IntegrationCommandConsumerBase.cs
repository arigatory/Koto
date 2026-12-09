using Koto.Application;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;
using Envelope = Wolverine.Envelope;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Base class for integration command consumers: correlation from the incoming envelope and logging.
/// An exception from <see cref="ExecuteAsync"/> goes to Wolverine's retry policy and the dead letter queue.
/// </summary>
/// <typeparam name="TCommand">The integration command type to handle.</typeparam>
public abstract class IntegrationCommandConsumerBase<TCommand>
    where TCommand : IIntegrationCommand
{
    private static readonly string _commandType = typeof(TCommand).Name;

    private readonly ILogger _logger;

    /// <summary>Initializes a new consumer with the required logger.</summary>
    protected IntegrationCommandConsumerBase(ILogger<IntegrationCommandConsumerBase<TCommand>> logger)
        => _logger = logger;

    /// <summary>
    /// Wolverine-discovered handler method.
    /// Delegates to <see cref="ExecuteAsync"/>; unhandled exceptions are re-thrown for DLQ routing.
    /// </summary>
    public async Task HandleAsync(TCommand command, Envelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        WolverineCorrelation.Adopt(envelope.CorrelationId);

        try
        {
            ConsumerLog.HandlingCommand(_logger, _commandType);
            await ExecuteAsync(command, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConsumerLog.CommandFailed(_logger, ex, _commandType);
            throw;
        }
    }

    /// <summary>Implement domain-specific handling for <paramref name="command"/>.</summary>
    protected abstract Task ExecuteAsync(TCommand command, CancellationToken ct);
}
