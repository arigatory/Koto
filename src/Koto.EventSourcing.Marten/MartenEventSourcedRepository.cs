using Koto.Application;
using Koto.Domain;
using Marten;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// Marten-backed implementation of <see cref="IEventSourcedRepository{TAgg,TId}"/>.
/// Requires <typeparamref name="TId"/> to be a <see cref="StronglyTypedId{Guid}"/>
/// so the underlying <see cref="Guid"/> can be used as the Marten stream identity.
/// <para>
/// Optimistic concurrency (ADR-030): a new aggregate (<see cref="EventSourcedAggregateRoot{TId}.Version"/> 0) starts its
/// stream, a loaded one appends with the version it was loaded at. If another command stored events in between (or
/// started a stream with the same id), the commit throws <see cref="System.Data.DBConcurrencyException"/> and nothing
/// is saved; <c>TransactionBehavior</c> repeats the command, and after the last attempt answers
/// <c>general.aggregate.conflict</c> (409).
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
    public async Task<TAgg?> GetByIdAsync(TId id, CancellationToken ct = default)
    {
        var events = await _session.Events.FetchStreamAsync(id.Value, token: ct).ConfigureAwait(false);
        if (events.Count == 0) return null;

        var domainEvents = events.Select(e => (IDomainEvent)e.Data);
        return EventSourcedAggregateRoot<TId>.Reconstitute<TAgg>(domainEvents);
    }

    /// <inheritdoc/>
    public async Task SaveAsync(TAgg aggregate, CancellationToken ct = default)
    {
        Append(aggregate);
        await MartenConflicts.SaveAsync(() => _session.SaveChangesAsync(ct)).ConfigureAwait(false);
        _tracker.ClearAll();
    }

    /// <inheritdoc/>
    public void Append(TAgg aggregate)
    {
        var events = aggregate.UncommittedEvents;
        if (events.Count == 0) return;

        var data = events.Cast<object>().ToArray();
        if (aggregate.Version == 0)
            _session.Events.StartStream<TAgg>(aggregate.Id.Value, data);
        else
            _session.Events.Append(aggregate.Id.Value, aggregate.Version + data.Length, data);
        _tracker.Track(aggregate);
    }
}
