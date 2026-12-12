using Koto.Application;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Base class for integration command consumers: correlation from the incoming message and logging.
/// An exception from <see cref="ExecuteAsync"/> goes to Wolverine's retry policy and the dead letter queue; Wolverine
/// logs it. Wolverine finds a public class derived from this base whatever its name (<see cref="IWolverineHandler"/>).
/// </summary>
/// <typeparam name="TCommand">The integration command type to handle.</typeparam>
public abstract class IntegrationCommandConsumerBase<TCommand> : IWolverineHandler
    where TCommand : IIntegrationCommand
{
    private static readonly string _commandType = typeof(TCommand).Name;

    private readonly ILogger _logger;

    /// <summary>Initializes a new consumer with the required logger.</summary>
    protected IntegrationCommandConsumerBase(ILogger<IntegrationCommandConsumerBase<TCommand>> logger)
        => _logger = logger;

    /// <summary>Wolverine-discovered handler method: delegates to <see cref="ExecuteAsync"/>.</summary>
    public async Task HandleAsync(TCommand command, IMessageContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        WolverineCorrelation.Adopt(context.Envelope?.CorrelationId);

        ConsumerLog.HandlingCommand(_logger, _commandType);
        await ExecuteAsync(command, ct).ConfigureAwait(false);
    }

    /// <summary>Implement domain-specific handling for <paramref name="command"/>.</summary>
    protected abstract Task ExecuteAsync(TCommand command, CancellationToken ct);
}
