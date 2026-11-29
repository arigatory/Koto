using Koto.Application;
using Koto.Domain;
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
    /// Also call <c>opts.PublishDomainEventsFromEntityFrameworkCore&lt;IHasDomainEvents, IDomainEvent&gt;(e => e.DomainEvents)</c>
    /// in your <c>WolverineOptions</c> to enable automatic domain event dispatch.
    /// </remarks>
    public static IServiceCollection AddKotoEFCore<TContext>(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configure)
        where TContext : KotoDbContext
    {
        services.AddDbContextWithWolverineIntegration<TContext>(configure);
        // Repository<,> depends on the abstract KotoDbContext; forward it to the concrete context
        // (TryAdd — with several contexts in one service the first registered one backs the generic repository).
        services.TryAddScoped<KotoDbContext>(sp => sp.GetRequiredService<TContext>());
        // The repositories and the unit of work of one handler must share one context instance. Wolverine 6 would
        // build TContext itself in generated handler code and refuse the KotoDbContext forwarding (a factory), so
        // both are resolved from the handler's scope: one instance, and no service-location error.
        services.ConfigureWolverine(opts =>
        {
            opts.CodeGeneration.AlwaysUseServiceLocationFor<TContext>();
            opts.CodeGeneration.AlwaysUseServiceLocationFor<KotoDbContext>();
        });
        services.AddScoped(typeof(IRepository<,>), typeof(Repository<,>));
        // Default unit of work: commits publish domain events through the Wolverine outbox.
        // TryAdd — a hand-written IUnitOfWork registered by the consumer wins.
        services.TryAddScoped<IUnitOfWork, EfCoreUnitOfWork<TContext>>();
        return services;
    }
}
