using System.Data;
using JasperFx;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// Turns Marten's concurrency failures into the one exception the retrying <c>TransactionBehavior</c> recognises,
/// <see cref="DBConcurrencyException"/> (ADR-029, ADR-030): Koto.Application never references a store.
/// </summary>
internal static class MartenConflicts
{
    /// <summary>Runs <paramref name="save"/>; a stream changed since it was loaded becomes <see cref="DBConcurrencyException"/>.</summary>
    public static async Task SaveAsync(Func<Task> save)
    {
        try
        {
            await save().ConfigureAwait(false);
        }
        catch (Exception exception) when (FindConflict(exception) is { } conflict)
        {
            throw new DBConcurrencyException(
                "The aggregate was changed by another command since it was loaded, so this commit would overwrite that " +
                $"change: {conflict.Message} Load it again and repeat the command (TransactionBehavior retries it).",
                exception);
        }
    }

    private static Exception? FindConflict(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is ConcurrencyException
                or JasperFx.Events.ExistingStreamIdCollisionException
                or global::Marten.Exceptions.ExistingStreamIdCollisionException)
                return current;
        }

        return null;
    }
}
