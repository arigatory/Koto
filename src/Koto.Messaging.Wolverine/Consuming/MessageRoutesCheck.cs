using System.Reflection;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// Runs once Wolverine has started (its routes are known only then): every integration event of the assemblies the
/// service named — given to <c>UseKotoInProcessMessaging</c> / <c>UseKotoKafka</c> or to <c>AddKotoApplication</c> — has a
/// route, a consumer in the service or a Kafka topic (owner decision 4, round 4). Wolverine drops a published message without a route, and the
/// event is lost without an error. A consumer class Wolverine cannot see (not public) stops the start as well: its event
/// would silently have no consumer. Registered by <c>UseKotoInProcessMessaging</c>.
/// </summary>
/// <remarks>
/// An event type in an assembly nobody named is not seen here (Wolverine's own default, the entry assembly, does not
/// count: under a test runner it is the test assembly); the unit of work sends the event and throws when it has no route
/// (the second line). A nested type that is not public (a test double) is not checked either.
/// </remarks>
internal sealed class MessageRoutesCheck(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<IWolverineRuntime>() is not { } runtime)
            return Task.CompletedTask;

        var types = Assemblies().SelectMany(Loadable).Distinct().Where(type => !type.IsNested || type.IsVisible).ToList();
        var problems = types
            .Where(type => typeof(IIntegrationEvent).IsAssignableFrom(type) && IsConcrete(type)
                           && runtime.RoutingFor(type).Routes.Length == 0)
            .Select(type =>
                $"{type.FullName} has no route: publishing it would lose it without an error. Give it a consumer in the " +
                $"service (a public IntegrationEventConsumerBase<{type.Name}>) or a Kafka topic (a Topic constant, its " +
                "assembly given to PublishIntegrationEvents)")
            .Concat(types
                .Where(type => IsConcrete(type) && !type.IsVisible && IsConsumer(type))
                .Select(type =>
                    $"{type.FullName} is not public, so Wolverine does not see it and its messages have no consumer: make it public"))
            .Concat((services.GetService<ListenedEvents>()?.All ?? [])
                .Where(type => services.GetService<HandlerGraph>()?.ChainFor(type) is null)
                .Select(type =>
                    $"{type.FullName} is read from Kafka (ListenToIntegrationEvent), but no consumer handles it: every " +
                    $"message would be lost. Write a public IntegrationEventConsumerBase<{type.Name}> in an assembly given " +
                    "to UseKotoKafka"))
            .ToList();
        if (problems.Count == 0)
            return Task.CompletedTask;

        throw new InvalidOperationException("Koto: the messaging is not wired correctly:\n - " + string.Join("\n - ", problems));
    }

    /// <summary>The assemblies given to <c>UseKotoInProcessMessaging</c>, kept in the registrations.</summary>
    internal static NamedAssemblies Scanned(IServiceCollection registrations)
    {
        if (registrations.FirstOrDefault(d => d.ServiceType == typeof(NamedAssemblies))?.ImplementationInstance is NamedAssemblies named)
            return named;
        named = new NamedAssemblies();
        registrations.AddSingleton(named);
        return named;
    }

    private IEnumerable<Assembly> Assemblies() =>
        (services.GetService<NamedAssemblies>()?.All ?? [])
            .Concat(services.GetService<KotoApplicationAssemblies>()?.Assemblies ?? []);

    /// <summary>The events <c>ListenToIntegrationEvent</c> reads from Kafka, kept in the registrations.</summary>
    internal static ListenedEvents Listened(IServiceCollection registrations)
    {
        if (registrations.FirstOrDefault(d => d.ServiceType == typeof(ListenedEvents))?.ImplementationInstance is ListenedEvents listened)
            return listened;
        listened = new ListenedEvents();
        registrations.AddSingleton(listened);
        return listened;
    }

    internal sealed class ListenedEvents
    {
        private readonly List<Type> _all = [];

        public IReadOnlyList<Type> All => _all;

        public void Add(Type type)
        {
            if (!_all.Contains(type))
                _all.Add(type);
        }
    }

    internal sealed class NamedAssemblies
    {
        private readonly List<Assembly> _all = [];

        public IReadOnlyList<Assembly> All => _all;

        public void Add(IEnumerable<Assembly> assemblies) =>
            _all.AddRange(assemblies.Distinct().Where(a => !_all.Contains(a)).ToList());
    }

    private static IEnumerable<Type> Loadable(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException partial)
        {
            return partial.Types.OfType<Type>();
        }
    }

    private static bool IsConcrete(Type type) => type is { IsAbstract: false, IsInterface: false, IsGenericTypeDefinition: false };

    private static bool IsConsumer(Type type)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsGenericType && current.GetGenericTypeDefinition() is var definition
                && (definition == typeof(IntegrationEventConsumerBase<>) || definition == typeof(IntegrationCommandConsumerBase<>)))
                return true;
        }

        return false;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
