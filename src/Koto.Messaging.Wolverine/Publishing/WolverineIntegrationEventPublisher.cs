using Koto.Application;

namespace Koto.Messaging.Wolverine.Publishing;

/// <summary>
/// Publishes integration events through the transactional outbox of the current unit of work (ADR-030): the event is
/// handed to the scope's <see cref="IUnitOfWork"/> (<see cref="IIntegrationEventOutbox"/>), written in the commit's
/// transaction and sent to the broker after it. When the command fails or throws, the rollback drops the event with
/// the changes it describes, so other services never hear about something that did not happen.
/// <para>
/// There must be a unit of work to carry the event: a scope without one (no <c>AddKotoEFCore</c> /
/// <c>AddKotoMarten</c>), or with a hand-written <see cref="IUnitOfWork"/> that does not implement
/// <see cref="IIntegrationEventOutbox"/>, gets an <see cref="InvalidOperationException"/> instead of a message sent
/// outside any transaction. An event published in a scope that never commits is dropped with that scope, like an
/// unsaved change.
/// </para>
/// </summary>
public sealed class WolverineIntegrationEventPublisher : IIntegrationEventPublisher
{
    private readonly IUnitOfWork? _unitOfWork;

    /// <summary>Initializes the publisher over the scope's unit of work.</summary>
    /// <param name="unitsOfWork">The scope's <see cref="IUnitOfWork"/>, when one is registered.</param>
    public WolverineIntegrationEventPublisher(IEnumerable<IUnitOfWork> unitsOfWork)
    {
        ArgumentNullException.ThrowIfNull(unitsOfWork);
        _unitOfWork = unitsOfWork.LastOrDefault();
    }

    /// <inheritdoc/>
    public Task PublishAsync(IIntegrationEvent integrationEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        if (_unitOfWork is not IIntegrationEventOutbox outbox)
        {
            throw new InvalidOperationException(
                $"Cannot publish {integrationEvent.GetType().Name}: integration events leave the service with the commit of " +
                "the current unit of work (transactional outbox), and " +
                (_unitOfWork is null
                    ? "this scope has no IUnitOfWork. Register one with AddKotoEFCore or AddKotoMarten. "
                    : $"its IUnitOfWork ({_unitOfWork.GetType().Name}) cannot carry integration events: implement " +
                      "IIntegrationEventOutbox or use the Koto unit of work. ") +
                "A Wolverine handler without a database can return the event as a cascading message instead.");
        }

        outbox.Enqueue(integrationEvent);
        return Task.CompletedTask;
    }
}
