using Koto.Application;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// Thrown by <see cref="DomainEventHandler{TEvent}"/> when the reaction to a domain event could not be committed: the
/// command was refused and there is no compensation, the compensation was refused too, or the command kept losing write
/// conflicts. Wolverine retries the event and moves it to the dead letter queue after the last attempt; the message
/// names the command and its errors.
/// </summary>
public sealed class DomainEventRefusedException : Exception
{
    /// <summary>Creates the exception for the refused <paramref name="command"/>.</summary>
    public DomainEventRefusedException(
        string handler, Guid eventId, ICommand command, IReadOnlyList<EnrichedError> errors, ICommand? compensation)
        : base(Describe(handler, eventId, command, errors, compensation))
    {
        ArgumentNullException.ThrowIfNull(command);
        Handler = handler;
        EventId = eventId;
        Command = command;
        Errors = errors;
    }

    /// <summary>The handler that reacted.</summary>
    public string Handler { get; }

    /// <summary>The id of the domain event.</summary>
    public Guid EventId { get; }

    /// <summary>The command that was refused.</summary>
    public ICommand Command { get; }

    /// <summary>Why it was refused.</summary>
    public IReadOnlyList<EnrichedError> Errors { get; }

    private static string Describe(
        string handler, Guid eventId, ICommand command, IReadOnlyList<EnrichedError> errors, ICommand? compensation)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(errors);
        var codes = string.Join(", ", errors.Select(e => e.Code));
        var name = command.GetType().Name;
        if (compensation is not null)
            return $"{handler}: the compensation {name} for event {eventId} was refused ({codes}); the event will be retried.";
        if (errors.Any(e => e.Code == "general.aggregate.conflict"))
            return $"{handler}: {name} for event {eventId} kept losing write conflicts; the event will be retried.";
        return $"{handler}: {name} for event {eventId} was refused ({codes}) and the handler has no compensation " +
               "(override IfRefused to undo the first change); the event will be retried and then dead-lettered.";
    }
}
