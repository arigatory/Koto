using System.Reflection;
using Koto.Application;
using Koto.Domain;
using Koto.Messaging.Wolverine.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// Startup check of the domain event road (ADR-036), run once the host has started: a handler of a domain event that
/// takes a repository, the unit of work or a DbContext must commit what it changes — under Wolverine's transaction
/// (<c>AutoApplyTransactions()</c>, <c>[Transactional]</c>) or with its own <c>CommitAsync</c> / <c>SaveChangesAsync</c>.
/// Otherwise the change is lost without a word (re-review reprobe-b N1), and the start stops with the way to write it:
/// <see cref="DomainEventHandler{TEvent}"/>. Translators and Koto's base handlers are not checked.
/// </summary>
internal sealed class DomainEventHandlersCheck(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var graph = services.GetRequiredService<HandlerGraph>();
        var problems = new List<string>();
        foreach (var chain in AllChains(graph))
        {
            if (!typeof(IDomainEvent).IsAssignableFrom(chain.MessageType) || chain.IsTransactional)
                continue;

            foreach (var call in chain.Handlers)
            {
                if (IsKotoRoad(call.HandlerType) || Storage(call.HandlerType, call.Method) is not { } storage)
                    continue;
                if (UnderWolverinesTransaction(call.HandlerType, call.Method) || Commits(call.Method))
                    continue;

                var eventName = chain.MessageType.Name;
                problems.Add(
                    $"{call.HandlerType.FullName}.{call.Method.Name} handles the domain event {eventName} and takes " +
                    $"{storage}, but nothing commits what it changes: the change would be lost without a word. Write it as " +
                    $"a DomainEventHandler<{eventName}> that sends a command (the command is validated, committed, repeated " +
                    "on a conflict, and the event is handled once), or run it under Wolverine's transaction " +
                    "(opts.Policies.AutoApplyTransactions() or [Transactional]).");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Koto domain event check failed:" + Environment.NewLine +
                string.Join(Environment.NewLine, problems.Distinct().Select(p => "- " + p)));
        }

        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private static IEnumerable<HandlerChain> AllChains(HandlerGraph graph)
    {
        foreach (var chain in graph.Chains)
        {
            yield return chain;
            foreach (var separated in chain.ByEndpoint)
                yield return separated;
        }
    }

    private static bool IsKotoRoad(Type handlerType)
    {
        for (var type = handlerType; type is not null; type = type.BaseType)
        {
            if (type.IsGenericType
                && type.GetGenericTypeDefinition() is var definition
                && (definition == typeof(DomainEventHandler<>) || definition == typeof(DomainEventTranslator<,>)))
                return true;
        }

        return false;
    }

    // The storage the handler takes: as a parameter of the handler method or of the class's constructor.
    private static string? Storage(Type handlerType, MethodInfo method)
    {
        var parameters = method.GetParameters().Select(p => p.ParameterType)
            .Concat(handlerType.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType));
        return parameters.Select(Describe).FirstOrDefault(d => d is not null);
    }

    private static string? Describe(Type type)
    {
        if (type == typeof(IUnitOfWork))
            return nameof(IUnitOfWork);
        if (IsDbContext(type))
            return type.Name;
        if (Implements(type, typeof(IRepository<,>)) || Implements(type, typeof(IEventSourcedRepository<,>)))
            return type.IsGenericType ? $"{type.Name.Split('`')[0]}<{string.Join(", ", type.GetGenericArguments().Select(a => a.Name))}>" : type.Name;
        return null;
    }

    private static bool Implements(Type type, Type genericInterface) =>
        type.GetInterfaces().Append(type).Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == genericInterface);

    // By name: this package does not reference EF Core.
    private static bool IsDbContext(Type type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.FullName == "Microsoft.EntityFrameworkCore.DbContext")
                return true;
        }

        return false;
    }

    // AutoApplyTransactions marks the chain when the graph is compiled; the attribute is applied only when the handler's
    // code is generated (on its first message), so it is read here.
    private static bool UnderWolverinesTransaction(Type handlerType, MethodInfo method) =>
        method.IsDefined(typeof(global::Wolverine.Attributes.TransactionalAttribute), inherit: true)
        || handlerType.IsDefined(typeof(global::Wolverine.Attributes.TransactionalAttribute), inherit: true);

    private static bool Commits(MethodInfo method) =>
        CompiledCode.BodyOf(method).SelectMany(CompiledCode.CallsIn).Any(called =>
            (called.Name == nameof(IUnitOfWork.CommitAsync) && typeof(IUnitOfWork).IsAssignableFrom(called.DeclaringType))
            || (called.Name is "SaveChangesAsync" or "SaveChanges" && called.DeclaringType is { } owner && IsDbContext(owner)));
}
