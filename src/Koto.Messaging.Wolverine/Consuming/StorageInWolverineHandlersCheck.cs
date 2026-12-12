using System.Data;
using System.Data.Common;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// One road (ADR-042): only the Koto unit of work commits. A Wolverine handler (a consumer, a subscriber of a worker)
/// does not touch storage — a <c>DbContext</c> or its factory, a Marten <c>IDocumentSession</c> or <c>IDocumentStore</c>,
/// a connection or a data source, <see cref="IUnitOfWork"/>, a repository or <see cref="IIntegrationEventPublisher"/> —
/// directly or through a service it takes, and it does not locate services (<see cref="IServiceProvider"/>,
/// <see cref="IServiceScopeFactory"/>): it sends a command through <see cref="ICqrsDispatcher"/>.
/// </summary>
/// <remarks>
/// Every public method of a handler class counts, not only <c>Handle</c>: Wolverine also calls <c>Handles</c>,
/// <c>Consume(s)</c> and the middleware methods <c>Before</c>, <c>Load</c>, <c>Validate</c>, <c>After</c>,
/// <c>Finally</c>…, with injected parameters; so do the middleware classes the service adds to every handler. A policy of
/// Wolverine, run while it builds its handlers, before any listener starts. The dependencies are followed through the
/// registrations by type, keyed ones included (<c>[FromKeyedServices]</c>, also the key a service passes on to its
/// own dependency), and through <c>IEnumerable&lt;T&gt;</c>, <c>Lazy&lt;T&gt;</c> and <c>Func&lt;T&gt;</c> to <c>T</c>.
/// Only the handlers Wolverine builds code for are read: a hand-written <c>MessageHandler</c> the service adds itself
/// (<c>AddMessageHandler</c>) is neither checked nor marked.
/// <para>
/// An early hint, not the guard: a service the container builds with a factory (<c>AddScoped&lt;IWriter&gt;(sp => …)</c>)
/// shows nothing of what it takes, and the check does not see it. The guard is at the write:
/// <see cref="WolverineHandlerFlow"/> makes a <c>KotoDbContext</c> or a Marten session refuse a save in the flow of a
/// Wolverine handler outside the transaction of a command.
/// </para>
/// </remarks>
internal sealed class StorageInWolverineHandlersCheck(IServiceCollection registrations) : IHandlerPolicy
{
    private const int MaxDepth = 8;

    // Services of these assemblies are not followed: the library, Wolverine and the framework reach storage on purpose
    // (the processed message store, the dispatcher, the message store of Wolverine).
    private static readonly string[] LibraryPrefixes =
        ["Wolverine", "JasperFx", "Marten", "Weasel", "Npgsql", "Confluent.", "Microsoft.", "System."];

    private static readonly HashSet<string> KotoPackages =
    [
        "Koto.Domain", "Koto.Application", "Koto.Validation", "Koto.Infrastructure.EFCore", "Koto.Infrastructure.Http",
        "Koto.EventSourcing.Marten", "Koto.Messaging.Wolverine", "Koto.Messaging.Wolverine.Postgres", "Koto.Observability",
        "Koto.Scheduling", "Koto.Api.AspNetCore", "Koto.Api.FastEndpoints", "Koto.Testing", "Koto.Testing.Integration",
    ];

    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var problems = chains
            .SelectMany(Classes)
            .Where(type => type.Assembly != typeof(HandlerGraph).Assembly)
            .Distinct()
            .Select(type => (Class: type, Path: StoragePath(type)))
            .Where(found => found.Path is not null)
            .Select(found => $"{found.Class.FullName} takes {found.Path}")
            .Distinct()
            .ToList();
        if (problems.Count == 0)
            return;

        throw new InvalidOperationException(
            "Koto: Wolverine handlers touch storage, but only the Koto unit of work commits (ADR-042):\n - " +
            string.Join("\n - ", problems) +
            "\nA Wolverine handler sends a command through ICqrsDispatcher, and the command's handler changes the " +
            "aggregates; a consumer of an integration event derives from IntegrationEventConsumerBase<TEvent> and returns " +
            "the command from ToCommandAsync. The command commits, handles its domain events and publishes its integration events.");
    }

    // The handler classes of a chain and the classes of the middleware Wolverine wove into it.
    private static IEnumerable<Type> Classes(HandlerChain chain) =>
        chain.Handlers.Select(call => call.HandlerType)
            .Concat(chain.Middleware.Concat(chain.Postprocessors).OfType<MethodCall>().Select(call => call.HandlerType))
            .Concat(chain.ByEndpoint.SelectMany(Classes));

    // "IUnitOfWork" or "OrderService → IOrderRepository", or null.
    private string? StoragePath(Type handler)
    {
        var dependencies = handler.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.DeclaringType != typeof(object) && !m.IsSpecialName)
            .SelectMany(m => m.GetParameters())
            .Concat(handler.GetConstructors().SelectMany(c => c.GetParameters()))
            .ToList();
        if (dependencies.Select(p => p.ParameterType).FirstOrDefault(LocatesServices) is { } locator)
            return Name(locator);

        var seen = new HashSet<(Type, object?)>();
        foreach (var dependency in dependencies)
        {
            if (Find(dependency.ParameterType, KeyOf(dependency, inherited: null), seen, depth: 0) is { } path)
                return path;
        }

        return null;
    }

    // The path starts with the name of the type it was asked about.
    private string? Find(Type type, object? key, HashSet<(Type, object?)> seen, int depth)
    {
        if (IsStorage(type))
            return Name(type);
        // IEnumerable<T>, Lazy<T>, Func<T>: what the handler gets is T, under the same key.
        if (Unwrapped(type) is { } inner)
            return Find(inner, key, seen, depth) is { } path ? Name(type) + path[Name(inner).Length..] : null;
        if (depth >= MaxDepth || IsLibrary(type) || !seen.Add((type, key)))
            return null;

        foreach (var implementation in Implementations(type, key))
        {
            foreach (var parameter in implementation.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                if (Find(parameter.ParameterType, KeyOf(parameter, inherited: key), seen, depth + 1) is { } deeper)
                    return $"{Name(type)} → {deeper}";
            }
        }

        return null;
    }

    // The key the container resolves the parameter under: the one the attribute names; with [FromKeyedServices] alone,
    // the key of the service the parameter belongs to (a handler has none); null without the attribute and with
    // [FromKeyedServices(null)], which asks for the registration without a key.
    private static object? KeyOf(ParameterInfo parameter, object? inherited) =>
        parameter.GetCustomAttribute<FromKeyedServicesAttribute>() switch
        {
            { LookupMode: ServiceKeyLookupMode.InheritKey } => inherited,
            { } keyed => keyed.Key,
            null => null,
        };

    private static Type? Unwrapped(Type type)
    {
        if (!type.IsConstructedGenericType)
            return null;
        var definition = type.GetGenericTypeDefinition();
        return definition == typeof(IEnumerable<>) || definition == typeof(Lazy<>) || definition == typeof(Func<>)
            ? type.GetGenericArguments()[0]
            : null;
    }

    // The types the container builds for the service under the key (null: the registrations without a key). A
    // registration with a factory or an instance names no type: the check does not see behind it.
    private IEnumerable<Type> Implementations(Type service, object? key)
    {
        var definition = service.IsConstructedGenericType ? service.GetGenericTypeDefinition() : null;
        var registered = registrations
            .Where(d => d.ServiceType == service || d.ServiceType == definition)
            .Select(d => Registered(d, key))
            .OfType<Type>()
            .Select(t => t.IsGenericTypeDefinition && service.IsConstructedGenericType ? Close(t, service) : t)
            .OfType<Type>();
        return service.IsInterface || service.IsAbstract ? registered : registered.Prepend(service).Distinct();
    }

    // ImplementationType of a keyed registration throws: each kind has its own property.
    private static Type? Registered(ServiceDescriptor descriptor, object? key)
    {
        if (!descriptor.IsKeyedService)
            return key is null ? descriptor.ImplementationType : null;
        return key is not null && (Equals(descriptor.ServiceKey, key) || Equals(descriptor.ServiceKey, KeyedService.AnyKey))
            ? descriptor.KeyedImplementationType
            : null;
    }

    private static Type? Close(Type open, Type service)
    {
        try
        {
            return open.MakeGenericType(service.GetGenericArguments());
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // A handler that takes the container can reach anything; a service of the application may take it for its own
    // reasons, so only the handler's own parameters count.
    private static bool LocatesServices(Type type) =>
        typeof(IServiceProvider).IsAssignableFrom(type) || type == typeof(IServiceScopeFactory) || type == typeof(IServiceScope);

    private static bool IsStorage(Type type)
    {
        if (type == typeof(IUnitOfWork) || type == typeof(IIntegrationEventPublisher)
            || IsOrExtends(type, typeof(IRepository<,>)) || IsOrExtends(type, typeof(IEventSourcedRepository<,>)))
            return true;
        if (type.FullName is "Marten.IDocumentSession" or "Marten.IDocumentStore")
            return true;
        if (typeof(DbDataSource).IsAssignableFrom(type) || typeof(IDbConnection).IsAssignableFrom(type))
            return true;
        if (type.IsGenericType && type.GetGenericTypeDefinition().FullName is "Microsoft.EntityFrameworkCore.IDbContextFactory`1")
            return true;
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.FullName is "Microsoft.EntityFrameworkCore.DbContext")
                return true;
        }

        return false;
    }

    private static bool IsLibrary(Type type)
    {
        var assembly = type.Assembly.GetName().Name ?? "";
        return KotoPackages.Contains(assembly) || LibraryPrefixes.Any(p => assembly.StartsWith(p, StringComparison.Ordinal));
    }

    private static bool IsOrExtends(Type type, Type openInterface) =>
        (type.IsGenericType && type.GetGenericTypeDefinition() == openInterface)
        || type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == openInterface);

    private static string Name(Type type) => type.IsGenericType
        ? $"{type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>"
        : type.Name;
}
