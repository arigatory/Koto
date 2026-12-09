using Koto.Application;
using Koto.Domain;
using Microsoft.EntityFrameworkCore.Storage;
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
/// </summary>
/// <typeparam name="TContext">The service's <see cref="KotoDbContext"/>.</typeparam>
public class EfCoreUnitOfWork<TContext> : IUnitOfWork, IIntegrationEventOutbox
    where TContext : KotoDbContext
{
    private readonly TContext _context;
    private readonly IDbContextOutbox? _outbox;
    private readonly List<IIntegrationEvent> _integrationEvents = [];
    private IDbContextTransaction? _transaction;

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
    public bool HasActiveTransaction => _transaction is not null;

    /// <inheritdoc/>
    public async Task BeginTransactionAsync(CancellationToken ct = default) =>
        _transaction = await _context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

    // An event nobody in the service reacts to is not published (ADR-030); the type check is cached.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> NotPublishedTypes = new();

    private static bool NotPublished(Type eventType) =>
        NotPublishedTypes.GetOrAdd(eventType, t => t.IsDefined(typeof(NotPublishedAttribute), inherit: false));

    /// <inheritdoc/>
    public void Enqueue(IIntegrationEvent integrationEvent)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        _integrationEvents.Add(integrationEvent);
    }

    /// <inheritdoc/>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        var domainEvents = _context.ChangeTracker
            .Entries<IHasDomainEvents>()
            .SelectMany(e => e.Entity.DomainEvents)
            .Where(e => !NotPublished(e.GetType()))
            .ToList();

        if (domainEvents.Count == 0 && _integrationEvents.Count == 0)
        {
            await _context.SaveChangesAsync(ct).ConfigureAwait(false);
            await CommitTransactionIfAnyAsync(ct).ConfigureAwait(false);
            return;
        }

        var outbox = _outbox
            ?? throw new InvalidOperationException(
                $"{domainEvents.Count + _integrationEvents.Count} event(s) " +
                $"({string.Join(", ", domainEvents.Cast<object>().Concat(_integrationEvents).Select(e => e.GetType().Name).Distinct())}) " +
                "are waiting for this commit, but no Wolverine outbox (IDbContextOutbox) is registered, so they would be lost. " +
                "Configure Wolverine with the EF Core outbox (UseWolverine + UseKotoDurableOutbox / AddKotoEFCore) " +
                "or register your own IUnitOfWork that dispatches domain events.");

        outbox.Enroll(_context);
        foreach (var domainEvent in domainEvents)
            await outbox.PublishAsync(domainEvent).ConfigureAwait(false);
        foreach (var integrationEvent in _integrationEvents)
            await outbox.PublishAsync(integrationEvent).ConfigureAwait(false);
        _integrationEvents.Clear();

        if (_transaction is null)
        {
            // Message envelopes and entity changes are saved in one transaction,
            // then the messages are sent.
            await outbox.SaveChangesAndFlushMessagesAsync(ct).ConfigureAwait(false);
            return;
        }

        // Explicit transaction: envelopes are written by the same SaveChanges; sending happens after the commit.
        await _context.SaveChangesAsync(ct).ConfigureAwait(false);
        await CommitTransactionIfAnyAsync(ct).ConfigureAwait(false);
        await outbox.FlushOutgoingMessagesAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task RollbackAsync(CancellationToken ct = default)
    {
        _integrationEvents.Clear();
        if (_transaction is not null)
        {
            await _transaction.RollbackAsync(ct).ConfigureAwait(false);
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }
    }

    private async Task CommitTransactionIfAnyAsync(CancellationToken ct)
    {
        if (_transaction is not null)
        {
            await _transaction.CommitAsync(ct).ConfigureAwait(false);
            await _transaction.DisposeAsync().ConfigureAwait(false);
            _transaction = null;
        }
    }
}
