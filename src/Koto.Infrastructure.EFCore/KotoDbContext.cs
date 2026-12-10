using Koto.Domain;
using Koto.Infrastructure.EFCore.Consistency;
using Koto.Infrastructure.EFCore.Conventions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// Abstract EF Core DbContext base for a Koto service:
/// <list type="bullet">
///   <item>converts strongly typed ids (<see cref="StronglyTypedIdConvention"/>);</item>
///   <item>protects every aggregate root with an optimistic concurrency token (ADR-029): <c>xmin</c> on PostgreSQL,
///   a <c>Version</c> counter elsewhere. A change of any part of the aggregate (a child entity, an owned value) is
///   checked against the root's token, so two parallel requests cannot both pass the aggregate's rules. Turn it
///   off for one aggregate with <see cref="EntityTypeBuilderExtensions.HasNoConcurrencyCheck{TEntity}"/>;</item>
///   <item>refuses a model in which <c>GetByIdAsync</c> would load an aggregate without its parts;</item>
///   <item>never drops domain events: a save clears them only after a publisher took them
///   (<see cref="EfCoreUnitOfWork{TContext}"/> through the outbox, the only road, ADR-030). Any other save with
///   pending events throws instead of losing them; inside a transaction the events may wait for Wolverine's commit
///   (<c>AutoApplyTransactions()</c>), and a commit that would leave them unpublished throws (ADR-035).</item>
/// </list>
/// </summary>
public abstract class KotoDbContext : DbContext
{
    private bool _domainEventsTaken;

    // Aggregates saved inside a transaction with their events still on them: Wolverine's commit takes the events
    // (KotoDomainEventScraper) before it commits; DomainEventsCommitGuard refuses a commit that would leave them behind.
    private List<IHasDomainEvents>? _awaitingCommit;

    /// <summary>Initializes a new <see cref="KotoDbContext"/>.</summary>
    protected KotoDbContext(DbContextOptions options) : base(options) { }

    /// <summary>
    /// Called by whoever has just handed the pending domain events of the tracked aggregates to a publisher
    /// (the unit of work): the next save may proceed and clears them after it succeeds.
    /// </summary>
    internal void DomainEventsTaken() => _domainEventsTaken = true;

    /// <summary>
    /// Integration events handed over by <c>IIntegrationEventPublisher</c> during the current unit of work. They live on the
    /// context (one per scope) so that whoever commits it — <see cref="EfCoreUnitOfWork{TContext}"/> or Wolverine's
    /// transaction through <see cref="Consistency.KotoDomainEventScraper"/> — sends them with the commit.
    /// </summary>
    internal List<Koto.Application.IIntegrationEvent> PendingIntegrationEvents { get; } = [];

    /// <summary>Whether the unit of work has taken the pending events for the save in progress.</summary>
    internal bool DomainEventsAreTaken => _domainEventsTaken;

    /// <inheritdoc/>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        try
        {
            var holders = PrepareSave();
            var result = base.SaveChanges(acceptAllChangesOnSuccess);
            ClearEvents(holders);
            return result;
        }
        finally
        {
            _domainEventsTaken = false;
        }
    }

    /// <inheritdoc/>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        try
        {
            var holders = PrepareSave();
            var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken).ConfigureAwait(false);
            ClearEvents(holders);
            return result;
        }
        finally
        {
            _domainEventsTaken = false;
        }
    }

    private List<IHasDomainEvents> PrepareSave()
    {
        ChangeTracker.DetectChanges();
        var entries = ChangeTracker.Entries().ToList();

        var holders = entries
            .Select(e => e.Entity)
            .OfType<IHasDomainEvents>()
            .Where(h => h.DomainEvents.Count > 0)
            .ToList();
        if (holders.Count > 0 && !_domainEventsTaken)
        {
            // A Wolverine handler whose transaction Wolverine commits: Koto's scraper takes the events at that commit,
            // which the commit guard checks — an explicit transaction nobody scrapes refuses to commit instead.
            if (Database.CurrentTransaction is null || !KotoDomainEventScraper.IsRegistered(ApplicationServices()))
            {
                var events = holders.SelectMany(h => h.DomainEvents).Select(e => e.GetType().Name).Distinct();
                throw new InvalidOperationException(
                    $"Koto: the tracked aggregates hold domain events ({string.Join(", ", events)}) that nobody has published, and " +
                    "SaveChanges would lose them. Commit through IUnitOfWork.CommitAsync() (the command pipeline does it for you): " +
                    "it saves and publishes them through the outbox in one transaction. A hand-written unit of work publishes " +
                    "the events itself and calls ClearDomainEvents() on each aggregate before saving.");
            }

            (_awaitingCommit ??= []).AddRange(holders);
            holders = [];
        }

        AggregateVersions.Stamp(entries);
        return holders;
    }

    /// <summary>
    /// Called just before the context's transaction commits: the events saved inside it must have been published by
    /// now (Wolverine's commit runs the scraper first). An explicit transaction that nobody scrapes would commit the
    /// rows and lose the events, so the commit is refused.
    /// </summary>
    internal void EnsureNoDomainEventIsLeftBehind()
    {
        var awaiting = _awaitingCommit;
        _awaitingCommit = null;
        // Aggregates the context no longer tracks belong to a transaction that ended without a commit.
        var left = awaiting?.Where(h => Entry(h).State != EntityState.Detached)
            .SelectMany(h => h.DomainEvents).Select(e => e.GetType().Name).Distinct().ToList();
        if (left is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Koto: this transaction would commit aggregates whose domain events ({string.Join(", ", left)}) nobody " +
                "published, and they would be lost. An explicit transaction around SaveChanges does not publish domain " +
                "events: commit through IUnitOfWork.CommitAsync() (the command pipeline does it for you, inside its own " +
                "transaction, raw SQL of the handler included), or let a Wolverine handler's transaction commit them.");
        }
    }

    /// <summary>The context's transaction rolled back: the events saved inside it are still on their aggregates.</summary>
    internal void ForgetDomainEventsAwaitingCommit() => _awaitingCommit = null;

    /// <inheritdoc/>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        ArgumentNullException.ThrowIfNull(optionsBuilder);
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.AddInterceptors(DomainEventsCommitGuard.Instance);
    }

    private IServiceProvider? ApplicationServices() =>
        this.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider;

    private static void ClearEvents(List<IHasDomainEvents> holders)
    {
        foreach (var holder in holders)
            holder.ClearDomainEvents();
    }

    /// <inheritdoc/>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Conventions.Add(_ => new StronglyTypedIdConvention());
        var postgres = string.Equals(Database.ProviderName, "Npgsql.EntityFrameworkCore.PostgreSQL", StringComparison.Ordinal);
        configurationBuilder.Conventions.Add(_ => new AggregateConcurrencyConvention(postgres));
        configurationBuilder.Conventions.Add(_ => new WholeAggregateConvention());
        RegisterStronglyTypedIdConversions(configurationBuilder);
    }

    /// <summary>
    /// Pre-convention registration of converters for ALL StronglyTypedId types from the
    /// assemblies of the context's domain entities. Without it EF discovery mistakes non-key
    /// references (e.g. <c>Order.CustomerId</c>) for navigations to entities — the finalizing
    /// convention runs too late (ADR-023 revision).
    /// </summary>
    private void RegisterStronglyTypedIdConversions(ModelConfigurationBuilder configurationBuilder)
    {
        var entityAssemblies = GetType()
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.PropertyType.IsGenericType
                && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(p => p.PropertyType.GetGenericArguments()[0].Assembly)
            .Distinct();

        foreach (var assembly in entityAssemblies)
        {
            foreach (var idType in SafeGetTypes(assembly))
            {
                if (idType.IsAbstract || !TryGetStronglyTypedIdRawType(idType, out var rawType))
                    continue;

                var converterType = typeof(ValueConverters.StronglyTypedIdValueConverter<,>)
                    .MakeGenericType(idType, rawType);
                configurationBuilder.Properties(idType).HaveConversion(converterType);
            }
        }
    }

    private static IEnumerable<Type> SafeGetTypes(System.Reflection.Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (System.Reflection.ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(t => t is not null)!;
        }
    }

    private static bool TryGetStronglyTypedIdRawType(
        Type type,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Type? rawType)
    {
        rawType = null;
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (baseType.IsGenericType && baseType.GetGenericTypeDefinition() == typeof(StronglyTypedId<>))
            {
                rawType = baseType.GetGenericArguments()[0];
                return true;
            }
        }

        return false;
    }
}
