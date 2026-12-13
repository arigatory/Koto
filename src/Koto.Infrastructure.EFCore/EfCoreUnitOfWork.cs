using Koto.Application;
using Koto.Domain;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// Default <see cref="IUnitOfWork"/> over a <see cref="KotoDbContext"/>: the only thing that commits in a Koto service
/// (ADR-042).
/// <para>
/// The unit of work is a database transaction (ADR-035): <see cref="BeginTransactionAsync"/> opens it and it is held
/// while the handler runs, so the handler's reads and its own SQL (<c>ExecuteSqlAsync</c>, <c>ExecuteUpdateAsync</c>)
/// belong to the command. <see cref="CommitAsync"/>, in that transaction:
/// </para>
/// <list type="number">
///   <item>saves the changes and hands the domain events the aggregates raised to their handlers
///   (<see cref="DomainEventDispatcher"/>, ADR-040), round after round while the handlers raise new ones — a handler sees
///   the changes of the command in its queries too;</item>
///   <item>refreshes the read models the command asked for (<see cref="IReadModels"/>, ADR-045): on PostgreSQL it
///   first takes an advisory lock per key until the transaction ends, so a second command that refreshes the same key
///   waits for this one to commit; then each projection runs once and what it wrote is saved;</item>
///   <item>lets every <see cref="ICommitParticipant"/> write (the mark of a consumed integration event);</item>
///   <item>writes the integration events handed over by <see cref="IIntegrationEventPublisher"/> into Wolverine's outbox
///   and commits; Wolverine sends them after the commit. An event without a route (no Kafka topic, no consumer of the
///   service) is not dropped: the commit rolls back with an exception that names it.</item>
/// </list>
/// <para>
/// A refusal of a domain event handler (<see cref="DomainEventRefusedException"/>) or any failure rolls everything back:
/// a failed <see cref="CommitAsync"/> does what <see cref="RollbackAsync"/> does. <see cref="RollbackAsync"/> rolls the
/// transaction back and forgets everything the attempt left in memory: tracked changes and queued integration events (each commit takes a fresh outbox, so a failed one leaves nothing for the next
/// commit of the scope). A lost race surfaces as <see cref="DBConcurrencyException"/>, which <c>TransactionBehavior</c>
/// turns into a repeat of the command in the same scope.
/// </para>
/// <para>
/// Domain events need no Wolverine. Integration events do: without an <see cref="IDbContextOutbox"/>
/// (<c>AddKotoEFCoreWithoutOutbox</c>) a commit with integration events throws instead of losing them.
/// </para>
/// </summary>
/// <typeparam name="TContext">The service's <see cref="KotoDbContext"/>.</typeparam>
public class EfCoreUnitOfWork<TContext> : IUnitOfWork, IIntegrationEventOutbox
    where TContext : KotoDbContext
{
    private readonly TContext _context;
    private readonly IWolverineRuntime? _wolverine;
    private readonly DomainEventDispatcher _domainEvents;
    private readonly ICommitParticipant[] _participants;
    private IDbContextTransaction? _transaction;

    /// <summary>Initializes the unit of work.</summary>
    /// <param name="context">The service's context.</param>
    /// <param name="outboxes">The Wolverine outbox when one is registered; empty otherwise. Each commit with integration
    /// events writes them through a fresh outbox of the same Wolverine runtime.</param>
    /// <param name="domainEvents">Hands the raised domain events to their handlers.</param>
    /// <param name="participants">What else writes in the transaction before it commits.</param>
    public EfCoreUnitOfWork(
        TContext context,
        IEnumerable<IDbContextOutbox> outboxes,
        DomainEventDispatcher domainEvents,
        IEnumerable<ICommitParticipant> participants)
    {
        ArgumentNullException.ThrowIfNull(outboxes);
        ArgumentNullException.ThrowIfNull(participants);
        _context = context;
        _wolverine = (outboxes.FirstOrDefault() as MessageBus)?.Runtime;
        _domainEvents = domainEvents;
        _participants = [.. participants];
    }

    /// <inheritdoc/>
    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        if (_transaction is not null)
            throw new InvalidOperationException("The unit of work already runs in a transaction: a command never runs inside another.");
        _transaction = await _context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void Enqueue(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        _context.PendingIntegrationEvents.Add(integrationEvent);
    }

    /// <inheritdoc/>
    /// <exception cref="DBConcurrencyException">Another request changed one of the saved aggregates first.</exception>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        // Inside a command only TransactionBehavior commits: a commit from the handler would commit half the command,
        // and the behavior would open a second transaction for the rest.
        CommandTransaction.EnsureTheCommandCommits();
        try
        {
            // Outside a command (a test that writes its data first) the commit runs in a transaction of its own.
            _transaction ??= await _context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await _domainEvents.DispatchAsync(SaveAndTakeRaisedAsync, LockReadModelsAsync, ct).ConfigureAwait(false);
            foreach (var participant in _participants)
                await participant.BeforeCommitAsync(_transaction.GetDbTransaction(), ct).ConfigureAwait(false);
            await CommitTransactionAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // A failed commit is a rollback: the transaction ends and the context forgets the attempt, so a later commit
            // of the scope writes nothing of it, whether or not RollbackAsync follows.
            var conflict = FindConflict(failure);
            var aggregates = conflict?.Entries.Select(e => e.Metadata.DisplayName()).Distinct().ToList();
            await RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            if (conflict is not null)
            {
                throw new DBConcurrencyException(
                    $"Another request changed {string.Join(", ", aggregates!)} at the same time; the changes were not saved.", conflict);
            }

            throw;
        }

        await EndTransactionAsync().ConfigureAwait(false);
    }

    // One round of the commit: take the events off the aggregates, then write the changes into the open transaction.
    private async Task<IReadOnlyList<IDomainEvent>> SaveAndTakeRaisedAsync(CancellationToken ct)
    {
        _context.ChangeTracker.DetectChanges();
        var raised = new List<IDomainEvent>();
        foreach (var entry in _context.ChangeTracker.Entries<IHasDomainEvents>())
        {
            if (entry.Entity.DomainEvents.Count == 0)
                continue;
            raised.AddRange(entry.Entity.DomainEvents);
            entry.Entity.ClearDomainEvents();
        }

        await _context.SaveChangesAsync(ct).ConfigureAwait(false);
        return raised;
    }

    // One round trip and one statement: an advisory lock per key of a read model, taken in the given order and held
    // until the transaction ends. One statement, so its two seconds are for all the keys together, as LockAsync's are
    // for all its rows; then the attempt loses the race (55P03). PostgreSQL only: on another database the refreshes of
    // one key are not put in order.
    private async Task LockReadModelsAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        var database = _context.Database;
        if (!string.Equals(database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal))
            return;

        var started = Stopwatch.GetTimestamp();
        try
        {
            await database.ExecuteSqlRawAsync(RowLock.ReadModels, [names.ToArray()], ct).ConfigureAwait(false);
        }
        catch (DbException e) when (RowLock.RanOut(e, Stopwatch.GetElapsedTime(started)))
        {
            throw new ReadModelLockTimeout(e);
        }
    }

    private async Task CommitTransactionAsync(CancellationToken ct)
    {
        var integrationEvents = _context.PendingIntegrationEvents;
        if (integrationEvents.Count == 0)
        {
            await _transaction!.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        if (_wolverine is null)
        {
            throw new InvalidOperationException(
                $"{integrationEvents.Count} integration event(s) " +
                $"({string.Join(", ", integrationEvents.Select(e => e.GetType().Name).Distinct())}) are waiting for this " +
                "commit, but no Wolverine outbox (IDbContextOutbox) is registered, so they would be lost. Configure Wolverine " +
                "with the EF Core outbox (UseWolverine + UseKotoDurableOutbox, AddKotoEFCore).");
        }

        // A fresh outbox for every commit: the envelopes of a commit that failed die with it, and a second commit in
        // the same scope is flushed like the first (a Wolverine message context flushes once). The envelopes are saved
        // in the unit of work's transaction, it is committed, then the messages are sent.
        var outbox = new DbContextOutbox(_wolverine, []);
        outbox.Enroll(_context);
        foreach (var integrationEvent in integrationEvents)
            await IntegrationEventRoutes.SendAsync(outbox, integrationEvent).ConfigureAwait(false);
        integrationEvents.Clear();
        await outbox.SaveChangesAndFlushMessagesAsync(ct).ConfigureAwait(false);
    }

    private static DbUpdateConcurrencyException? FindConflict(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DbUpdateConcurrencyException conflict)
                return conflict;
        }

        return null;
    }

    /// <inheritdoc/>
    public async Task RollbackAsync(CancellationToken ct = default)
    {
        // The database forgets what the attempt wrote (raw SQL included); the scope forgets the tracked changes and
        // the events that waited for the commit. A later commit — the repeat of the command or the next command of
        // the scope — starts clean.
        _context.PendingIntegrationEvents.Clear();
        _context.ChangeTracker.Clear();
        await EndTransactionAsync().ConfigureAwait(false);
    }

    private async Task EndTransactionAsync()
    {
        if (_transaction is null)
            return;
        var transaction = _transaction;
        _transaction = null;
        // Disposing rolls back what was not committed (a broken connection has nothing left to roll back) and does not
        // throw over a transaction that already completed, so the failure that ended the attempt is what the caller sees.
        await transaction.DisposeAsync().ConfigureAwait(false);
    }
}
