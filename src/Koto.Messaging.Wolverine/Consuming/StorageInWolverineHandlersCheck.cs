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
/// registrations.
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
            .Select(p => p.ParameterType)
            .ToList();
        if (dependencies.FirstOrDefault(LocatesServices) is { } locator)
            return Name(locator);

        var seen = new HashSet<Type>();
        foreach (var dependency in dependencies)
        {
            if (Find(dependency, seen, depth: 0) is { } path)
                return path;
        }

        return null;
    }

    private string? Find(Type type, HashSet<Type> seen, int depth)
    {
        if (IsStorage(type))
            return Name(type);
        if (depth >= MaxDepth || IsLibrary(type) || !seen.Add(type))
            return null;

        foreach (var implementation in Implementations(type))
        {
            foreach (var parameter in implementation.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                if (Find(parameter.ParameterType, seen, depth + 1) is { } deeper)
                    return $"{Name(type)} → {deeper}";
            }
        }

        return null;
    }

    private IEnumerable<Type> Implementations(Type service)
    {
        if (!service.IsInterface && !service.IsAbstract)
            return [service];
        var definition = service.IsConstructedGenericType ? service.GetGenericTypeDefinition() : null;
        return registrations
            .Where(d => !d.IsKeyedService && (d.ServiceType == service || d.ServiceType == definition))
            .Select(d => d.ImplementationType)
            .OfType<Type>()
            .Select(t => t.IsGenericTypeDefinition && service.IsConstructedGenericType ? Close(t, service) : t)
            .OfType<Type>();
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
