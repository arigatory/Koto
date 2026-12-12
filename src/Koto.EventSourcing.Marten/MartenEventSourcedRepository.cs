using Koto.Application;
using Koto.Domain;
using Marten;
using Npgsql;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// Marten-backed implementation of <see cref="IEventSourcedRepository{TAgg,TId}"/>.
/// Requires <typeparamref name="TId"/> to be a <see cref="StronglyTypedId{Guid}"/>
/// so the underlying <see cref="Guid"/> can be used as the Marten stream identity.
/// <para>
/// <see cref="Append"/> stages the aggregate in the unit of work; its commit hands the new events to their domain event
/// handlers and writes them into the stream (ADR-040). There is no other way to save: <c>session.SaveChangesAsync()</c>
/// over a staged aggregate throws instead of losing its events.
/// </para>
/// <para>
/// Optimistic concurrency (ADR-030): a new aggregate (<see cref="EventSourcedAggregateRoot{TId}.Version"/> 0) starts its
/// stream, a loaded one appends with the version it was loaded at. If another command stored events in between (or
/// started a stream with the same id), the commit throws <see cref="System.Data.DBConcurrencyException"/> and nothing
/// is saved; <c>TransactionBehavior</c> repeats the command, and after the last attempt answers
/// <c>general.aggregate.conflict</c> (409).
/// </para>
/// <para>
/// <see cref="LockAsync"/> locks the streams' rows of <c>mt_streams</c> in the order of their ids.
/// </para>
/// <para>
/// <see cref="GetByIdAsync"/> replays the whole stream. For long streams keep a snapshot
/// (<c>opts.Projections.Snapshot&lt;TAgg&gt;(SnapshotLifecycle.Inline)</c>) and read it for queries; see the README.
/// </para>
/// </summary>
public class MartenEventSourcedRepository<TAgg, TId> : IEventSourcedRepository<TAgg, TId>
    where TAgg : EventSourcedAggregateRoot<TId>
    where TId : StronglyTypedId<Guid>
{
    private readonly IDocumentSession _session;
    private readonly MartenAggregateTracker _tracker;

    /// <summary>Initializes a new <see cref="MartenEventSourcedRepository{TAgg,TId}"/>.</summary>
    public MartenEventSourcedRepository(IDocumentSession session, MartenAggregateTracker tracker)
    {
        _session = session;
        _tracker = tracker;
    }

    /// <inheritdoc/>
    /// <remarks>An aggregate staged in this unit of work is returned as it is now, with the events not yet committed.</remarks>
    public async Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_tracker.Find(typeof(TAgg), id.Value) is TAgg staged)
            return staged;

        _tracker.Read(typeof(TAgg), id.Value);
        var events = await _session.Events.FetchStreamAsync(id.Value, token: ct).ConfigureAwait(false);
        if (events.Count == 0) return null;

        var domainEvents = events.Select(e => (IDomainEvent)e.Data);
        return EventSourcedAggregateRoot<TId>.Reconstitute<TAgg>(domainEvents);
    }

    /// <inheritdoc/>
    public void Append(TAgg aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        _tracker.Track(_session, aggregate, typeof(TAgg), aggregate.Id.Value, aggregate.Version);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One round trip on the session's connection, in the transaction of the command: <c>SELECT id FROM mt_streams
    /// WHERE id = ANY(@ids) ORDER BY id FOR UPDATE</c> between the statements of <see cref="StreamLock"/>. Appending to a
    /// stream updates its row in <c>mt_streams</c>, so a command that locked the row first appends without a conflict.
    /// The lock waits two seconds in all, however many commands hold the streams in turn (<c>statement_timeout</c> for
    /// this statement alone, put back after it); then the attempt ends with SQLSTATE <c>55P03</c>, which
    /// <c>TransactionBehavior</c> repeats like a conflict. The two-second <c>lock_timeout</c> holds for the rest of the
    /// transaction.
    /// </remarks>
    public async Task LockAsync(IEnumerable<TId> ids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var streams = ids.Select(id => id.Value).Distinct().ToArray();
        if (!_tracker.Lock(typeof(TAgg), streams))
            return;

        var schema = _session.DocumentStore.Options.Events.DatabaseSchemaName;
        var command = ((NpgsqlConnection)_session.Connection!).CreateCommand();
        await using var _ = command.ConfigureAwait(false);
        command.CommandText =
            StreamLock.Before +
            $"SELECT id FROM {schema}.mt_streams WHERE id = ANY(@ids) ORDER BY id FOR UPDATE" +
            StreamLock.After;
        command.Parameters.AddWithValue("ids", streams);
        try
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.QueryCanceled && !ct.IsCancellationRequested)
        {
            // The lock does nothing but wait: cancelled by PostgreSQL, it waited the two seconds of the statement.
            throw new StreamLockTimeout(typeof(TAgg).Name, e);
        }
    }
}
