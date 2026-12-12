using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// Another request changed the same aggregate at the same time, and the command kept losing the race for
/// <see cref="Attempts"/> attempts. Returned by <see cref="TransactionBehavior{TRequest,TResponse}"/>; HTTP 409.
/// The client may repeat the request.
/// </summary>
/// <param name="Attempts">How many times the command ran before giving up.</param>
public sealed record AggregateConflict(int Attempts)
    : Error("general.aggregate.conflict", "The data was changed by another request at the same time. Repeat the request.");

/// <summary>
/// Saving broke a unique constraint (SQLSTATE 23505) on every attempt: what the command creates already exists.
/// Returned by <see cref="TransactionBehavior{TRequest,TResponse}"/>; HTTP 409. A handler that checks for the
/// duplicate itself answers with its own, more precise error.
/// </summary>
/// <param name="Attempts">How many times the command ran before giving up.</param>
public sealed record AggregateAlreadyExists(int Attempts)
    : Error("general.aggregate.already-exists", "What this request creates already exists.");
