using JasperFx;
using JasperFx.Events.Daemon;
using Koto.Application;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wolverine;
using Wolverine.Marten;

namespace Koto.EventSourcing.Marten;

/// <summary>DI registration helpers for <c>Koto.EventSourcing.Marten</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Configures Marten for a service that runs Wolverine: <see cref="IEventSourcedRepository{TAgg,TId}"/>,
    /// <see cref="MartenUnitOfWork"/> and the Wolverine outbox over Marten's session (<c>IntegrateWithWolverine</c>):
    /// integration events published by a command leave with its commit and never without it (ADR-030). Wolverine keeps
    /// its envelopes in Marten's database and every sending endpoint is durable, so the service does not call
    /// <c>UseKotoDurableOutbox</c> (Wolverine refuses two message stores at start).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The schema is created and updated on start, never dropped (<see cref="AutoCreate.CreateOrUpdate"/>). A service
    /// whose schema is migrated by a deployment step sets <c>opts.AutoCreateSchemaObjects = AutoCreate.None</c> in
    /// <paramref name="configure"/>.
    /// </para>
    /// <para>
    /// With async projections and more than one replica pass <see cref="DaemonMode.HotCold"/>: one node runs the
    /// projections and another takes over when it dies. <see cref="DaemonMode.Solo"/> is for a single replica only.
    /// </para>
    /// </remarks>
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
        AddMarten(services, connectionString, configure, asyncDaemon).IntegrateWithWolverine();

        // Marten registers its sessions with factories, which Wolverine 6 refuses to build in generated handler
        // code. Resolving them from the handler's scope also gives the repository and the unit of work one
        // session, so what a handler appends is what it commits.
        services.ConfigureWolverine(opts =>
        {
            // What UseKotoDurableOutbox does for an EF Core service: every outgoing message goes through the outbox.
            opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            opts.CodeGeneration.AlwaysUseServiceLocationFor<IDocumentSession>();
            opts.CodeGeneration.AlwaysUseServiceLocationFor<IQuerySession>();
        });

        return services;
    }

    /// <summary>
    /// Configures Marten for a service that does <b>not</b> run Wolverine: the repository and
    /// <see cref="MartenUnitOfWork"/> without an outbox. Events are stored as usual; publishing an integration event
    /// fails at commit instead of being lost. Schema and daemon defaults are those of <see cref="AddKotoMarten"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">PostgreSQL connection string.</param>
    /// <param name="configure">Optional additional Marten configuration.</param>
    /// <param name="asyncDaemon">Mode of the async projection daemon (null — do not start it).</param>
    public static IServiceCollection AddKotoMartenWithoutOutbox(
        this IServiceCollection services,
        string connectionString,
        Action<StoreOptions>? configure = null,
        DaemonMode? asyncDaemon = null)
    {
        AddMarten(services, connectionString, configure, asyncDaemon);
        return services;
    }

    private static MartenServiceCollectionExtensions.MartenConfigurationExpression AddMarten(
        IServiceCollection services,
        string connectionString,
        Action<StoreOptions>? configure,
        DaemonMode? asyncDaemon)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var marten = services.AddMarten(opts =>
        {
            opts.Connection(connectionString);
            opts.AutoCreateSchemaObjects = AutoCreate.CreateOrUpdate;
            configure?.Invoke(opts);
        });

        // Async projections (ProjectionLifecycle.Async) require a running daemon.
        if (asyncDaemon is not null)
            marten.AddAsyncDaemon(asyncDaemon.Value);

        services.AddScoped(
            typeof(IEventSourcedRepository<,>),
            typeof(MartenEventSourcedRepository<,>));
        services.AddScoped<MartenAggregateTracker>();
        services.TryAddScoped<DomainEventDispatcher>();
        // TryAdd: the consuming application's own implementation wins.
        services.TryAddScoped<IUnitOfWork, MartenUnitOfWork>();
        return marten;
    }
}
