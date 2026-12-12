using Koto.Application;
using Koto.Infrastructure.EFCore.Consistency;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace Koto.Infrastructure.EFCore;

/// <summary>DI registration helpers for <c>Koto.Infrastructure.EFCore</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="TContext"/> via Wolverine's EF Core integration
    /// (outbox in the same transaction) and the generic <see cref="Repository{TAgg,TId}"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="EfCoreUnitOfWork{TContext}"/> is the only thing that commits (ADR-042): domain events go to their
    /// handlers inside its transaction, integration events through Wolverine's outbox with its commit. Wolverine handlers
    /// do not take the context (a startup check of <c>Koto.Messaging.Wolverine</c> refuses them): they send a command.
    /// A statement that lost a race for a row (a deadlock, a serialization failure, a lock timeout, a row changed by
    /// another command) is logged by EF Core at <c>Debug</c> without the exception: <c>TransactionBehavior</c> repeats
    /// the command or answers it with 409. Every other database error keeps EF Core's level. The same holds for
    /// <see cref="AddKotoEFCoreWithoutOutbox{TContext}"/>.
    /// </remarks>
    public static IServiceCollection AddKotoEFCore<TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configure)
        where TContext : KotoDbContext
    {
        services.AddDbContextWithWolverineIntegration<TContext>(o => configure(o.QuietenLostRaces()));
        AddRepositories<TContext>(services);
        // The repositories and the unit of work of one handler must share one context instance: Wolverine resolves
        // it from the handler's scope instead of building its own in generated code.
        services.ConfigureWolverine(opts => opts.CodeGeneration.AlwaysUseServiceLocationFor<TContext>());
        AddUnitOfWork<TContext>(services);
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> for a service that does <b>not</b> run Wolverine: a plain
    /// <c>AddDbContext</c>, the generic <see cref="Repository{TAgg,TId}"/> and <see cref="EfCoreUnitOfWork{TContext}"/>
    /// as the default <see cref="IUnitOfWork"/> — the registrations such a service would otherwise write by hand.
    /// </summary>
    /// <remarks>
    /// Domain events work as with Wolverine: their handlers run inside the commit (ADR-040). There is no outbox, so
    /// integration events have nowhere to go: <see cref="EfCoreUnitOfWork{TContext}.CommitAsync"/> throws when one was
    /// published, instead of saving and dropping it; switch to <see cref="AddKotoEFCore{TContext}"/> with Wolverine then.
    /// </remarks>
    public static IServiceCollection AddKotoEFCoreWithoutOutbox<TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configure)
        where TContext : KotoDbContext
    {
        services.AddDbContext<TContext>(o => configure(o.QuietenLostRaces()));
        AddRepositories<TContext>(services);
        AddUnitOfWork<TContext>(services);
        return services;
    }

    // TryAdd — a hand-written IUnitOfWork registered by the application wins.
    private static void AddUnitOfWork<TContext>(IServiceCollection services)
        where TContext : KotoDbContext
    {
        services.TryAddScoped<DomainEventDispatcher>();
        services.TryAddScoped<IUnitOfWork, EfCoreUnitOfWork<TContext>>();
    }

    // The generic repository works on the concrete context through a holder; TryAdd — with several contexts in one
    // service the first registered one backs the generic repository.
    private static void AddRepositories<TContext>(IServiceCollection services)
        where TContext : KotoDbContext
    {
        services.TryAddScoped<RepositoryContext, RepositoryContext<TContext>>();
        services.TryAddScoped(typeof(IRepository<,>), typeof(Repository<,>));
    }
}
