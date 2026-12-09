using Koto.Application;
using Koto.Domain;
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
    /// Domain events are published by <see cref="EfCoreUnitOfWork{TContext}"/> on commit; do not also switch on
    /// Wolverine's <c>PublishDomainEventsFromEntityFrameworkCore</c> (every event would be delivered twice, ADR-030).
    /// </remarks>
    public static IServiceCollection AddKotoEFCore<TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configure)
        where TContext : KotoDbContext
    {
        services.AddDbContextWithWolverineIntegration<TContext>(configure);
        AddRepositories<TContext>(services);
        // The repositories and the unit of work of one handler must share one context instance: Wolverine resolves
        // it from the handler's scope instead of building its own in generated code.
        services.ConfigureWolverine(opts => opts.CodeGeneration.AlwaysUseServiceLocationFor<TContext>());
        // A Wolverine handler whose transaction Wolverine commits (AutoApplyTransactions) publishes the aggregates'
        // domain events through its outbox before the save; KotoDbContext refuses to drop events nobody took.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDomainEventScraper, KotoDomainEventScraper>());
        // Default unit of work: commits publish domain events through the Wolverine outbox.
        // TryAdd — a hand-written IUnitOfWork registered by the consumer wins.
        services.TryAddScoped<IUnitOfWork, EfCoreUnitOfWork<TContext>>();
        return services;
    }

    /// <summary>
    /// Registers <typeparamref name="TContext"/> for a service that does <b>not</b> run Wolverine: a plain
    /// <c>AddDbContext</c>, the generic <see cref="Repository{TAgg,TId}"/> and <see cref="EfCoreUnitOfWork{TContext}"/>
    /// as the default <see cref="IUnitOfWork"/> — the registrations such a service would otherwise write by hand.
    /// </summary>
    /// <remarks>
    /// There is no outbox, so domain events have nowhere to go: <see cref="EfCoreUnitOfWork{TContext}.CommitAsync"/>
    /// throws when a tracked aggregate raised one, instead of saving and dropping it. Use this for services whose
    /// aggregates raise no domain events; once they do, switch to <see cref="AddKotoEFCore{TContext}"/> with Wolverine
    /// or register your own <see cref="IUnitOfWork"/> before this call (TryAdd — yours wins).
    /// </remarks>
    public static IServiceCollection AddKotoEFCoreWithoutOutbox<TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configure)
        where TContext : KotoDbContext
    {
        services.AddDbContext<TContext>(configure);
        AddRepositories<TContext>(services);
        services.TryAddScoped<IUnitOfWork, EfCoreUnitOfWork<TContext>>();
        return services;
    }

    // The generic repository works on the concrete context through a holder that is not itself a DbContext
    // registration (Wolverine's AutoApplyTransactions() refuses a second DbContext type) but depends on TContext by
    // its constructor, so Wolverine sees which context a handler that takes a repository uses. TryAdd — with several
    // contexts in one service the first registered one backs the generic repository.
    private static void AddRepositories<TContext>(IServiceCollection services)
        where TContext : KotoDbContext
    {
        services.TryAddScoped<RepositoryContext, RepositoryContext<TContext>>();
        services.TryAddScoped(typeof(IRepository<,>), typeof(Repository<,>));
    }
}
