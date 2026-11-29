using JasperFx;
using Koto.Application;
using JasperFx.Events.Daemon;
using Marten;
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

        return services;
    }
}
