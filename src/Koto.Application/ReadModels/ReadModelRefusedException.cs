using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// An <see cref="IReadModelProjection{TKey}"/> refused to refresh its read model, so the command is refused: the unit
/// of work rolls back everything the command did. <c>TransactionBehavior</c> answers the command with
/// <see cref="Errors"/>; a direct <c>IUnitOfWork.CommitAsync</c> gets this exception.
/// </summary>
public sealed class ReadModelRefusedException : Exception
{
    /// <summary>Creates the exception for the refusal of <paramref name="projection"/>.</summary>
    public ReadModelRefusedException(Type projection, ErrorList<EnrichedError> errors)
        : base($"{projection?.Name} refused to refresh its read model with {string.Join(", ", errors.Select(e => e.Code))}; " +
               "the command is refused and nothing of it is saved.")
    {
        ArgumentNullException.ThrowIfNull(projection);
        Projection = projection;
        Errors = errors;
    }

    /// <summary>The projection that refused.</summary>
    public Type Projection { get; }

    /// <summary>Its errors: the answer of the command.</summary>
    public ErrorList<EnrichedError> Errors { get; }
}
