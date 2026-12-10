using System.Reflection;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// One road (ADR-042): only the Koto unit of work commits. A Wolverine handler (a consumer, a subscriber of a worker)
/// does not touch storage — a <c>DbContext</c>, a Marten <c>IDocumentSession</c>, <see cref="IUnitOfWork"/>, a
/// repository or <see cref="IIntegrationEventPublisher"/> — directly or through a service it takes: it sends a command
/// through <see cref="ICqrsDispatcher"/>. Checked once the host has started, when Wolverine's handler graph is complete;
/// the dependencies are followed through the registrations.
/// </summary>
internal sealed class StorageInWolverineHandlersCheck(IServiceProvider services, IServiceCollection registrations)
    : IHostedLifecycleService
{
    private const int MaxDepth = 8;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<HandlerGraph>() is not { } graph)
            return Task.CompletedTask;

        var problems = graph.Chains
            .SelectMany(chain => chain.Handlers)
            .Select(handler => handler.HandlerType)
            .Where(type => type.Assembly != typeof(HandlerGraph).Assembly)
            .Distinct()
            .Select(type => (Handler: type, Path: StoragePath(type)))
            .Where(found => found.Path is not null)
            .Select(found => $"{found.Handler.FullName} takes {found.Path}")
            .ToList();
        if (problems.Count == 0)
            return Task.CompletedTask;

        throw new InvalidOperationException(
            "Koto: Wolverine handlers touch storage, but only the Koto unit of work commits (ADR-042):\n - " +
            string.Join("\n - ", problems) +
            "\nA Wolverine handler sends a command through ICqrsDispatcher, and the command's handler changes the " +
            "aggregates; a consumer of an integration event derives from IntegrationEventConsumerBase<TEvent> and returns " +
            "the command from ToCommand. The command commits, handles its domain events and publishes its integration events.");
    }

    // "IUnitOfWork" or "OrderService → IOrderRepository", or null.
    private string? StoragePath(Type handler)
    {
        var dependencies = handler.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Where(m => m.Name is "Handle" or "HandleAsync" or "Consume" or "ConsumeAsync")
            .SelectMany(m => m.GetParameters())
            .Concat(handler.GetConstructors().SelectMany(c => c.GetParameters()))
            .Select(p => p.ParameterType);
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
        if (depth >= MaxDepth || !seen.Add(type))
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

    private static bool IsStorage(Type type)
    {
        if (type == typeof(IUnitOfWork) || type == typeof(IIntegrationEventPublisher)
            || IsOrExtends(type, typeof(IRepository<,>)) || IsOrExtends(type, typeof(IEventSourcedRepository<,>)))
            return true;
        if (type.FullName is "Marten.IDocumentSession")
            return true;
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.FullName is "Microsoft.EntityFrameworkCore.DbContext")
                return true;
        }

        return false;
    }

    private static bool IsOrExtends(Type type, Type openInterface) =>
        (type.IsGenericType && type.GetGenericTypeDefinition() == openInterface)
        || type.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == openInterface);

    private static string Name(Type type) => type.IsGenericType
        ? $"{type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>"
        : type.Name;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
