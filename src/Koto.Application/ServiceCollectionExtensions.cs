using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Koto.Application;

/// <summary>
/// Configures which <see cref="IPipelineBehavior{TRequest,TResponse}"/>s wrap every
/// command/query. Behaviors execute in the order they are added: the first added
/// behavior is outermost. Recommended order: Logging → Validation → Transaction.
/// </summary>
public sealed class KotoApplicationOptions
{
    internal List<Type> BehaviorTypes { get; } = [];

    /// <summary>
    /// When <c>true</c> (default), <c>AddKotoApplication</c> fails fast if a command or query in the
    /// scanned assemblies has no handler there, has more than one, or declares a result wrapper as its
    /// result (<c>ICommand&lt;Result&lt;T&gt;&gt;</c> instead of <c>ICommand&lt;T&gt;</c>). Disable only when
    /// handlers are registered by hand or live in assemblies that are not scanned.
    /// </summary>
    public bool ValidateHandlers { get; set; } = true;

    /// <summary>
    /// Adds an open-generic pipeline behavior, e.g. <c>typeof(LoggingBehavior&lt;,&gt;)</c>.
    /// The container closes it over each concrete command/query type at dispatch time.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="openGenericBehaviorType"/> does not implement <see cref="IPipelineBehavior{TRequest,TResponse}"/>.</exception>
    public KotoApplicationOptions AddBehavior(Type openGenericBehaviorType)
    {
        ArgumentNullException.ThrowIfNull(openGenericBehaviorType);
        var implementsBehavior = openGenericBehaviorType
            .GetInterfaces()
            .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IPipelineBehavior<,>));
        if (!implementsBehavior)
            throw new ArgumentException(
                $"{openGenericBehaviorType.Name} must implement IPipelineBehavior<,>.",
                nameof(openGenericBehaviorType));
        BehaviorTypes.Add(openGenericBehaviorType);
        return this;
    }

    /// <summary>Adds <see cref="LoggingBehavior{TRequest,TResponse}"/> (request name, elapsed time, outcome).</summary>
    public KotoApplicationOptions AddLoggingBehavior() => AddBehavior(typeof(LoggingBehavior<,>));

    internal TransactionBehaviorOptions? TransactionOptions { get; private set; }

    /// <summary>
    /// Adds <see cref="TransactionBehavior{TRequest,TResponse}"/> (wraps commands in an
    /// <see cref="IUnitOfWork"/> transaction; rolls back on failure results; repeats a command that lost a write
    /// conflict in the same scope and answers <c>general.aggregate.conflict</c> when the attempts run out).
    /// Requires an <see cref="IUnitOfWork"/> registration: the host refuses to start without one.
    /// </summary>
    /// <param name="maxAttempts">How many times a command runs when it keeps losing write conflicts, the first run included
    /// (default 5); <c>1</c> turns repeating off.</param>
    /// <param name="slowTransaction">A transaction held longer is logged at <c>Warning</c>; default
    /// <see cref="TransactionBehaviorOptions.SlowTransactionThreshold"/> (500 ms), <see cref="Timeout.InfiniteTimeSpan"/> turns it off.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAttempts"/> is less than 1.</exception>
    public KotoApplicationOptions AddTransactionBehavior(int maxAttempts = 5, TimeSpan? slowTransaction = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        TransactionOptions = slowTransaction is { } threshold
            ? new TransactionBehaviorOptions { MaxAttempts = maxAttempts, SlowTransactionThreshold = threshold }
            : new TransactionBehaviorOptions { MaxAttempts = maxAttempts };
        return AddBehavior(typeof(TransactionBehavior<,>));
    }
}

/// <summary>DI registration helpers for <c>Koto.Application</c>.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="CqrsDispatcher"/> as <see cref="ICqrsDispatcher"/>, scans
    /// <paramref name="assemblies"/> for all command and query handlers and fails fast when a
    /// command or query has no handler. No pipeline behaviors are registered — use the
    /// <see cref="AddKotoApplication(IServiceCollection, Action{KotoApplicationOptions}, Assembly[])"/>
    /// overload to opt in.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assemblies">Assemblies to scan for handler implementations.</param>
    public static IServiceCollection AddKotoApplication(
        this IServiceCollection services,
        params Assembly[] assemblies)
        => services.AddKotoApplication(_ => { }, assemblies);

    /// <summary>
    /// Registers <see cref="CqrsDispatcher"/>, scans <paramref name="assemblies"/> for command, query and domain event
    /// handlers (<see cref="IDomainEventHandler{TEvent}"/>) and projections of read models
    /// (<see cref="IReadModelProjection{TKey}"/>, asked for through <see cref="IReadModels"/>),
    /// registers the pipeline behaviors configured via <paramref name="configure"/> and, unless
    /// <see cref="KotoApplicationOptions.ValidateHandlers"/> is disabled, fails fast when a command or
    /// query in those assemblies has no handler, more than one, or a result wrapper as its result type.
    /// Behaviors execute in the order added (first = outermost); they are registered as
    /// open generics and close over the concrete command/query type at dispatch time.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures pipeline behaviors, e.g. <c>o =&gt; o.AddLoggingBehavior().AddTransactionBehavior()</c>.</param>
    /// <param name="assemblies">Assemblies to scan for handler implementations.</param>
    /// <exception cref="InvalidOperationException">A scanned command or query has no handler, several, or a result wrapper as its result type, or a query handler takes IUnitOfWork.</exception>
    public static IServiceCollection AddKotoApplication(
        this IServiceCollection services,
        Action<KotoApplicationOptions> configure,
        params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(assemblies);

        services.TryAddScoped<ICqrsDispatcher, CqrsDispatcher>();
        services.TryAddScoped<DomainEventDispatcher>();
        // The refreshes of read models a command asks for; the dispatcher of the scope runs them at the commit.
        services.TryAddScoped<ReadModelRequests>();
        services.TryAddScoped<IReadModels>(provider => provider.GetRequiredService<ReadModelRequests>());
        // Handlers take the time from a TimeProvider; a registered one (a fake clock in tests) wins.
        services.TryAddSingleton(TimeProvider.System);
        RegisterAssemblies(services, assemblies);

        var options = new KotoApplicationOptions();
        configure(options);
        // TryAddEnumerable: a behavior type is registered once however many times it is added.
        foreach (var behaviorType in options.BehaviorTypes)
            services.TryAddEnumerable(ServiceDescriptor.Transient(typeof(IPipelineBehavior<,>), behaviorType));

        if (options.TransactionOptions is { } transactionOptions)
            services.Replace(ServiceDescriptor.Singleton(transactionOptions));

        // Wiring mistakes stop the application before the first command: at host start, at
        // ValidateKoto() or at the first dispatch, whichever comes first.
        var settings = Singleton(services, () => new KotoApplicationSettings());
        settings.Add(options, assemblies);
        settings.Services ??= services;
        services.TryAddSingleton<KotoStartupValidator>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, KotoStartupHostedService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IKotoStartupCheck, TransactionWiringCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IKotoStartupCheck, HandlerDependenciesCheck>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IKotoStartupCheck, DomainEventHandlersCheck>());

        // Ordered by name: the handlers of one domain event run in this order (ADR-040).
        var scannedTypes = assemblies
            .SelectMany(AssemblyScanning.GetLoadableTypes)
            .Where(t => !t.IsAbstract && !t.IsInterface && !t.IsGenericTypeDefinition)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        foreach (var type in scannedTypes)
        {
            foreach (var iface in type.GetInterfaces().Where(IsHandlerInterface))
                services.AddTransient(iface, type);
            // A projection is asked for by its own type (IReadModels.Refresh<TProjection, TKey>).
            if (IsReadModelProjection(type))
                services.TryAddTransient(type);
        }

        if (options.ValidateHandlers)
        {
            var problems = HandlerRegistrationValidator.FindProblems(scannedTypes);
            if (problems.Count > 0)
            {
                throw new InvalidOperationException(
                    "Koto: commands and queries in the scanned assemblies are not wired correctly:\n - " +
                    string.Join("\n - ", problems) +
                    "\nEvery command and query needs exactly one handler and a bare result type; a query handler does not write. " +
                    "Set KotoApplicationOptions.ValidateHandlers = false only if handlers are registered by hand.");
            }
        }

        return services;
    }

    private static void RegisterAssemblies(IServiceCollection services, Assembly[] assemblies) =>
        Singleton(services, () => new KotoApplicationAssemblies()).Add(assemblies);

    // A singleton instance shared by every AddKotoApplication call, so their settings accumulate.
    private static T Singleton<T>(IServiceCollection services, Func<T> create)
        where T : class
    {
        if (services.FirstOrDefault(d => d.ServiceType == typeof(T))?.ImplementationInstance is T existing)
            return existing;
        var created = create();
        services.AddSingleton(created);
        return created;
    }

    internal static bool IsReadModelProjection(Type type) =>
        type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadModelProjection<>));

    internal static bool IsHandlerInterface(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() is { } def &&
        (def == typeof(ICommandHandler<>) ||
         def == typeof(ICommandHandler<,>) ||
         def == typeof(IQueryHandler<,>) ||
         def == typeof(IDomainEventHandler<>));
}
