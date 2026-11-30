using JasperFx;
using Koto.Application;
using JasperFx.Events.Daemon;
using Marten;
using Wolverine;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.EventSourcing.Marten;

/// <summary>DI registration helpers for <c>Koto.EventSourcing.Marten</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Configures Marten with the given <paramref name="connectionString"/> and registers
    /// <see cref="IEventSourcedRepository{TAgg,TId}"/> → <see cref="MartenEventSourcedRepository{TAgg,TId}"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">PostgreSQL connection string.</param>
    /// <param name="configure">Optional additional Marten configuration.</param>
    /// <param name="asyncDaemon">Mode of the async projection daemon (null — do not start it).</param>
    public static IServiceCollection AddKotoMarten(
        this IServiceCollection services,
        string connectionString,
        Action<StoreOptions>? configure = null,
        DaemonMode? asyncDaemon = null)
    {
        var marten = services.AddMarten(opts =>
        {
            opts.Connection(connectionString);
            opts.AutoCreateSchemaObjects = AutoCreate.All;
            configure?.Invoke(opts);
        });

        // Async projections (ProjectionLifecycle.Async) require a running daemon.
        if (asyncDaemon is not null)
            marten.AddAsyncDaemon(asyncDaemon.Value);

        services.AddScoped(
            typeof(IEventSourcedRepository<,>),
            typeof(MartenEventSourcedRepository<,>));
        services.AddScoped<MartenAggregateTracker>();
        // TryAdd: the consuming application's own implementation wins.
        Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions
            .TryAddScoped<Koto.Application.IUnitOfWork, MartenUnitOfWork>(services);

        // Marten registers its sessions with factories, which Wolverine 6 refuses to build in generated handler
        // code. Resolving them from the handler's scope also gives the repository and the unit of work one
        // session, so what a handler appends is what it commits. Harmless when the service runs no Wolverine.
        services.ConfigureWolverine(opts =>
        {
            opts.CodeGeneration.AlwaysUseServiceLocationFor<IDocumentSession>();
            opts.CodeGeneration.AlwaysUseServiceLocationFor<IQuerySession>();
        });

        return services;
    }
}
