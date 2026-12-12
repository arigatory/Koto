using JasperFx;
using JasperFx.Events.Daemon;
using Koto.Application;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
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
    /// The schema (ADR-030 §7): in the <c>Development</c> environment, and without a host environment (a console, a
    /// test without a host), Marten creates and updates it on first use (<see cref="AutoCreate.CreateOrUpdate"/>).
    /// Anywhere else it does not touch it (<see cref="AutoCreate.None"/>) and the host checks at start that the
    /// database matches the configuration (<c>AssertDatabaseMatchesConfigurationOnStartup</c>): a service whose
    /// migration did not run stops at start with the list of differences, not at its first request. An application that
    /// owns its schema adds one line: <c>services.AddKotoMarten(…).ApplyAllDatabaseChangesOnStartup();</c>. Wolverine's
    /// envelope tables are not the application's: Wolverine creates and updates them in every environment.
    /// The check and the migration see the registered document types only (<c>opts.Schema.For&lt;T&gt;()</c>,
    /// projections): a commit that writes a type registered nowhere throws, in every environment.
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
    /// <returns>Marten's configuration, for one more line such as <c>.ApplyAllDatabaseChangesOnStartup()</c>.</returns>
    public static MartenServiceCollectionExtensions.MartenConfigurationExpression AddKotoMarten(
        this IServiceCollection services,
        string connectionString,
        Action<StoreOptions>? configure = null,
        DaemonMode? asyncDaemon = null)
    {
        var marten = AddMarten(services, connectionString, configure, asyncDaemon);
        // Wolverine's envelope tables are Koto's infrastructure, like koto.consumed_messages: Wolverine keeps them
        // itself in every environment. The application's schema follows the environment (see remarks).
        marten.IntegrateWithWolverine(wolverine => wolverine.AutoCreate = AutoCreate.CreateOrUpdate);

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

        return marten;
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
    /// <returns>Marten's configuration, for one more line such as <c>.ApplyAllDatabaseChangesOnStartup()</c>.</returns>
    public static MartenServiceCollectionExtensions.MartenConfigurationExpression AddKotoMartenWithoutOutbox(
        this IServiceCollection services,
        string connectionString,
        Action<StoreOptions>? configure = null,
        DaemonMode? asyncDaemon = null) =>
        AddMarten(services, connectionString, configure, asyncDaemon);

    private static MartenServiceCollectionExtensions.MartenConfigurationExpression AddMarten(
        IServiceCollection services,
        string connectionString,
        Action<StoreOptions>? configure,
        DaemonMode? asyncDaemon)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // The host registers its environment before the services are configured.
        var environment = services.LastOrDefault(d => d.ServiceType == typeof(IHostEnvironment))?.ImplementationInstance
            as IHostEnvironment;
        var ownsTheSchema = environment is null || environment.IsDevelopment();

        var marten = services.AddMarten(opts =>
        {
            opts.Connection(connectionString);
            opts.AutoCreateSchemaObjects = ownsTheSchema ? AutoCreate.CreateOrUpdate : AutoCreate.None;
            // A Wolverine handler does not save a session: the command it sends does (ADR-042).
            opts.Listeners.Add(WolverineHandlerSaves.Refused);
            configure?.Invoke(opts);
        });
        if (!ownsTheSchema)
            marten.AssertDatabaseMatchesConfigurationOnStartup();
        // A document type registered nowhere is refused at commit, in every environment (review4-runtime 7).
        RegisteredDocuments.RememberWhenBuilt(services);

        // Marten learns event types on the first append, too late for the schema check and for applying the schema on
        // start: the events of the domain's event-sourced aggregates are registered up front.
        services.ConfigureMarten((provider, opts) =>
        {
            if (provider.GetService<KotoApplicationAssemblies>() is { } application)
                opts.Events.AddEventTypes(EventTypes(application.DomainAssemblies));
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

    private static IEnumerable<Type> EventTypes(IEnumerable<System.Reflection.Assembly> domain) =>
        domain
            .Where(assembly => AssemblyScanning.GetLoadableTypes(assembly).Any(IsEventSourced))
            .SelectMany(AssemblyScanning.GetLoadableTypes)
            .Where(t => t is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false }
                        && typeof(Koto.Domain.IDomainEvent).IsAssignableFrom(t));

    private static bool IsEventSourced(Type type) =>
        !type.IsAbstract && typeof(Koto.Domain.IEventSourcedAggregate).IsAssignableFrom(type);
}
