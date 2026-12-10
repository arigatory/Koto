using Koto.Application;
using Koto.Domain;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.EntityFrameworkCore;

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
/// No database transaction is held while the handler runs (ADR-029): <see cref="BeginTransactionAsync"/> opens the
/// unit of work, not a connection, and <see cref="CommitAsync"/> writes everything in one short transaction (the
/// optimistic concurrency token of each aggregate guards what the handler read). A lost race surfaces as
/// <see cref="DBConcurrencyException"/>, which <c>TransactionBehavior</c> turns into a repeat of the command.
/// <see cref="RollbackAsync"/> forgets every change the handler made.
/// </para>
/// </summary>
/// <typeparam name="TContext">The service's <see cref="KotoDbContext"/>.</typeparam>
public class EfCoreUnitOfWork<TContext> : IUnitOfWork, IIntegrationEventOutbox
    where TContext : KotoDbContext
{
    private readonly TContext _context;
    private readonly IDbContextOutbox? _outbox;
    private bool _open;

    /// <summary>Initializes the unit of work.</summary>
    /// <param name="context">The service's context.</param>
    /// <param name="outboxes">The Wolverine outbox when one is registered; empty otherwise.</param>
    public EfCoreUnitOfWork(TContext context, IEnumerable<IDbContextOutbox> outboxes)
    {
        ArgumentNullException.ThrowIfNull(outboxes);
        _context = context;
        _outbox = outboxes.FirstOrDefault();
    }

    /// <inheritdoc/>
    public bool HasActiveTransaction => _open;

    /// <inheritdoc/>
    public Task BeginTransactionAsync(CancellationToken ct = default)
    {
        _open = true;
        return Task.CompletedTask;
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
        catch (Exception failure) when (FindConflict(failure) is { } conflict)
        {
            var aggregates = conflict.Entries.Select(e => e.Metadata.DisplayName()).Distinct();
            throw new DBConcurrencyException(
                $"Another request changed {string.Join(", ", aggregates)} at the same time; the changes were not saved.", conflict);
        }
        finally
        {
            _open = false;
        }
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

        if (domainEvents.Count == 0 && _context.PendingIntegrationEvents.Count == 0)
        {
            // Whatever events remain are [NotPublished]: nobody reacts to them, so the save may clear them.
            _context.DomainEventsTaken();
            await _context.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        var outbox = _outbox
            ?? throw new InvalidOperationException(
                $"{domainEvents.Count + _context.PendingIntegrationEvents.Count} event(s) " +
                $"({string.Join(", ", domainEvents.Cast<object>().Concat(_context.PendingIntegrationEvents).Select(e => e.GetType().Name).Distinct())}) " +
                "are waiting for this commit, but no Wolverine outbox (IDbContextOutbox) is registered, so they would be lost. " +
                "Configure Wolverine with the EF Core outbox (UseWolverine + UseKotoDurableOutbox / AddKotoEFCore) " +
                "or register your own IUnitOfWork that dispatches domain events.");

        outbox.Enroll(_context);
        foreach (var domainEvent in domainEvents)
            await outbox.PublishAsync(domainEvent).ConfigureAwait(false);
        foreach (var integrationEvent in _context.PendingIntegrationEvents)
            await outbox.PublishAsync(integrationEvent).ConfigureAwait(false);
        _context.PendingIntegrationEvents.Clear();

        // Message envelopes and entity changes are saved in one transaction, then the messages are sent.
        _context.DomainEventsTaken();
        await outbox.SaveChangesAndFlushMessagesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task RollbackAsync(CancellationToken ct = default)
    {
        // Nothing reached the database: forgetting the tracked changes and the queued integration events is the
        // rollback. Without it a later commit in the same scope would save what the failed command left behind.
        _context.PendingIntegrationEvents.Clear();
        _context.ChangeTracker.Clear();
        _open = false;
        return Task.CompletedTask;
    }
}
