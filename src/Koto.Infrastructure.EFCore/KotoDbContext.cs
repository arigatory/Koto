using Koto.Application;
using Koto.Domain;
using Koto.Infrastructure.EFCore.Consistency;
using Koto.Infrastructure.EFCore.Conventions;
using Microsoft.EntityFrameworkCore;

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
///   <item>never drops domain events: a save of aggregates that still hold events throws. The unit of work
///   (<see cref="EfCoreUnitOfWork{TContext}"/>) takes them off the aggregates and hands them to their handlers in the
///   transaction of the commit (ADR-040); nothing else saves aggregates with events;</item>
///   <item>is not saved by a Wolverine handler (ADR-042): a save in the flow of one, outside the transaction of a
///   command it sent, throws before anything is written (<see cref="WolverineHandlerFlow"/>). Such a handler reaches
///   the context through a service the start-up check cannot follow (one built by a factory).</item>
/// </list>
/// </summary>
public abstract class KotoDbContext : DbContext
{
    /// <summary>Initializes a new <see cref="KotoDbContext"/>.</summary>
    protected KotoDbContext(DbContextOptions options) : base(options) { }

    /// <summary>
    /// Integration events handed over by <c>IIntegrationEventPublisher</c> during the current unit of work. They live on the
    /// context (one per scope) so that the commit of <see cref="EfCoreUnitOfWork{TContext}"/> sends them.
    /// </summary>
    internal List<IIntegrationEvent> PendingIntegrationEvents { get; } = [];

    // The transaction in which a repository took its locks (LockAsync): one call per transaction.
    internal object? LockedIn { get; set; }

    /// <inheritdoc/>
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        WolverineHandlerFlow.EnsureACommandWrites(GetType());
        PrepareSave();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <inheritdoc/>
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        // The sensor at the point of the write: one read of an AsyncLocal outside a Wolverine handler.
        WolverineHandlerFlow.EnsureACommandWrites(GetType());
        PrepareSave();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void PrepareSave()
    {
        ChangeTracker.DetectChanges();
        var entries = ChangeTracker.Entries().ToList();

        var events = entries
            .Select(e => e.Entity)
            .OfType<IHasDomainEvents>()
            .SelectMany(h => h.DomainEvents)
            .Select(e => e.GetType().Name)
            .Distinct()
            .ToList();
        if (events.Count > 0)
        {
            throw new InvalidOperationException(
                $"Koto: the tracked aggregates hold domain events ({string.Join(", ", events)}) that nobody has handled, and " +
                "SaveChanges would lose them. Commit through IUnitOfWork.CommitAsync() (the command pipeline does it for you): " +
                "it hands the events to their handlers and saves everything in one transaction.");
        }

        AggregateVersions.Stamp(entries);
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
