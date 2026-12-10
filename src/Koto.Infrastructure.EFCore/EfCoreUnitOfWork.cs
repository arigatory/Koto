using Koto.Application;
using Koto.Domain;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Wolverine.EntityFrameworkCore;
using Wolverine.Runtime;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// Default <see cref="IUnitOfWork"/> over a <see cref="KotoDbContext"/>.
/// <para>
/// On commit, uncommitted domain events from all tracked aggregates are published through
/// Wolverine's EF Core outbox (<see cref="IDbContextOutbox"/>) in the same transaction as the
/// entity changes — this is what makes the README flow
/// (<c>aggregate.DoSomething() → CommitAsync() → outbox → in-process handler</c>) work from
/// plain HTTP endpoints, not only inside Wolverine message handlers.
/// </para>
/// <para>
/// It is the only road domain events take (ADR-030): Wolverine's own scraping is not switched on, so an event is
/// published once, whether the commit runs in <c>TransactionBehavior</c> or in a Wolverine handler.
/// </para>
/// <para>
/// Integration events handed over by <see cref="IIntegrationEventPublisher"/> (<see cref="IIntegrationEventOutbox"/>)
/// travel the same way: written with the commit, sent after it, dropped by <see cref="RollbackAsync"/>.
/// </para>
/// <para>
/// Without events the commit is a plain <c>SaveChangesAsync</c>. If there are events and no
/// <see cref="IDbContextOutbox"/> is registered, <see cref="CommitAsync"/> throws instead of losing them silently.
/// </para>
/// <para>
/// The unit of work is a database transaction (ADR-035): <see cref="BeginTransactionAsync"/> opens it and it is held
/// while the handler runs, so the handler's reads and its own SQL (<c>ExecuteSqlAsync</c>, <c>ExecuteUpdateAsync</c>)
/// belong to the command. <see cref="CommitAsync"/> saves the changes and the outbox envelopes in it and commits;
/// <see cref="RollbackAsync"/> rolls it back and forgets everything the attempt left in memory: tracked changes,
/// queued integration events and the outbox envelopes (each commit takes a fresh outbox, so a failed one leaves
/// nothing for the next commit of the scope). A lost race surfaces as <see cref="DBConcurrencyException"/>, which
/// <c>TransactionBehavior</c> turns into a repeat of the command in the same scope.
/// </para>
/// <para>
/// When the context already runs in a transaction somebody else opened (a Wolverine handler under
/// <c>AutoApplyTransactions()</c>), <see cref="HasActiveTransaction"/> is <c>true</c>: a command dispatched there
/// joins that transaction, and its owner commits.
/// </para>
/// </summary>
/// <typeparam name="TContext">The service's <see cref="KotoDbContext"/>.</typeparam>
public class EfCoreUnitOfWork<TContext> : IUnitOfWork, IIntegrationEventOutbox
    where TContext : KotoDbContext
{
    private readonly TContext _context;
    private readonly IWolverineRuntime? _wolverine;
    private IDbContextTransaction? _transaction;

    /// <summary>Initializes the unit of work.</summary>
    /// <param name="context">The service's context.</param>
    /// <param name="outboxes">The Wolverine outbox when one is registered; empty otherwise. Each commit with events
    /// writes them through a fresh outbox of the same Wolverine runtime.</param>
    public EfCoreUnitOfWork(TContext context, IEnumerable<IDbContextOutbox> outboxes)
    {
        ArgumentNullException.ThrowIfNull(outboxes);
        _context = context;
        _wolverine = (outboxes.FirstOrDefault() as MessageBus)?.Runtime;
    }

    /// <inheritdoc/>
    public bool HasActiveTransaction => _transaction is not null || _context.Database.CurrentTransaction is not null;

    /// <inheritdoc/>
    /// <remarks>The <see cref="System.Data.Common.DbTransaction"/> the context runs in, whoever opened it.</remarks>
    public object? CurrentTransaction => _context.Database.CurrentTransaction?.GetDbTransaction();

    /// <inheritdoc/>
    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        if (HasActiveTransaction)
            throw new InvalidOperationException(
                "The unit of work already runs in a transaction; a nested command joins it instead of beginning another.");
        _transaction = await _context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
    }

    // An event nobody in the service reacts to is not published (ADR-030); the type check is cached.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> NotPublishedTypes = new();

    private static bool NotPublished(Type eventType) =>
        NotPublishedTypes.GetOrAdd(eventType, t => t.IsDefined(typeof(NotPublishedAttribute), inherit: false));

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
        try
        {
            await SaveAsync(ct).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // The transaction is over either way; RollbackAsync forgets what the attempt left in memory.
            await EndTransactionAsync().ConfigureAwait(false);
            if (FindConflict(failure) is { } conflict)
            {
                var aggregates = conflict.Entries.Select(e => e.Metadata.DisplayName()).Distinct();
                throw new DBConcurrencyException(
                    $"Another request changed {string.Join(", ", aggregates)} at the same time; the changes were not saved.", conflict);
            }

            throw;
        }

        await EndTransactionAsync().ConfigureAwait(false);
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

    private async Task SaveAsync(CancellationToken ct)
    {
        var domainEvents = _context.ChangeTracker
            .Entries<IHasDomainEvents>()
            .SelectMany(e => e.Entity.DomainEvents)
            .Where(e => !NotPublished(e.GetType()))
            .ToList();

        var hasEvents = domainEvents.Count > 0 || _context.PendingIntegrationEvents.Count > 0;
        if (hasEvents && _wolverine is null)
        {
            throw new InvalidOperationException(
                $"{domainEvents.Count + _context.PendingIntegrationEvents.Count} event(s) " +
                $"({string.Join(", ", domainEvents.Cast<object>().Concat(_context.PendingIntegrationEvents).Select(e => e.GetType().Name).Distinct())}) " +
                "are waiting for this commit, but no Wolverine outbox (IDbContextOutbox) is registered, so they would be lost. " +
                "Configure Wolverine with the EF Core outbox (UseWolverine + UseKotoDurableOutbox / AddKotoEFCore) " +
                "or register your own IUnitOfWork that dispatches domain events.");
        }

        // A commit without BeginTransactionAsync (a Wolverine handler that commits itself) still runs in a transaction
        // of its own, so a failure leaves nothing open behind it. A transaction somebody else opened is theirs.
        if (!HasActiveTransaction && (hasEvents || _context.ChangeTracker.HasChanges()))
            _transaction = await _context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        if (!hasEvents)
        {
            // Whatever events remain are [NotPublished]: nobody reacts to them, so the save may clear them.
            _context.DomainEventsTaken();
            await _context.SaveChangesAsync(ct).ConfigureAwait(false);
            if (_transaction is not null)
                await _transaction.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        // A fresh outbox for every commit: the envelopes of a commit that failed die with it, and a second commit in
        // the same scope is flushed like the first (a Wolverine message context flushes once).
        // No scrapers: the unit of work hands the events over itself.
        var outbox = new DbContextOutbox(_wolverine!, []);
        outbox.Enroll(_context);
        foreach (var domainEvent in domainEvents)
            await outbox.PublishAsync(domainEvent).ConfigureAwait(false);
        foreach (var integrationEvent in _context.PendingIntegrationEvents)
            await outbox.PublishAsync(integrationEvent).ConfigureAwait(false);
        _context.PendingIntegrationEvents.Clear();

        // Message envelopes and entity changes are saved in the unit of work's transaction, it is committed, then
        // the messages are sent.
        _context.DomainEventsTaken();
        await outbox.SaveChangesAndFlushMessagesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task RollbackAsync(CancellationToken ct = default)
    {
        // The database forgets what the attempt wrote (raw SQL included); the scope forgets the tracked changes and
        // the events that waited for the commit. A later commit — the repeat of the command or the next command of
        // the scope — starts clean.
        _context.PendingIntegrationEvents.Clear();
        _context.ChangeTracker.Clear();
        _context.ForgetDomainEventsAwaitingCommit();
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
