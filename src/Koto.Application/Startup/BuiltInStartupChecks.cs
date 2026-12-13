using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>Commands and queries among scanned types.</summary>
internal static class RequestTypes
{
    public static bool IsRequest(Type type) =>
        !type.IsAbstract && !type.IsInterface && !type.IsGenericTypeDefinition
        && (typeof(ICommandBase).IsAssignableFrom(type) || typeof(IQueryBase).IsAssignableFrom(type));

    /// <summary>The handler interface and the response type the pipeline closes over, or <c>null</c> for an unknown shape.</summary>
    public static (Type Handler, Type Response)? Contract(Type request)
    {
        if (typeof(ICommand).IsAssignableFrom(request))
            return (typeof(ICommandHandler<>).MakeGenericType(request), typeof(AppResult));

        foreach (var contract in request.GetInterfaces().Where(i => i.IsGenericType))
        {
            var definition = contract.GetGenericTypeDefinition();
            var result = contract.GetGenericArguments()[0];
            if (definition == typeof(ICommand<>))
                return (typeof(ICommandHandler<,>).MakeGenericType(request, result), typeof(AppResult<>).MakeGenericType(result));
            if (definition == typeof(IQuery<>))
                return (typeof(IQueryHandler<,>).MakeGenericType(request, result), typeof(AppResult<>).MakeGenericType(result));
        }

        return null;
    }
}

/// <summary>
/// A unit of work and the transaction behavior go together, in both directions; the log wraps the transaction.
/// </summary>
internal sealed class TransactionWiringCheck(KotoApplicationSettings settings) : IKotoStartupCheck
{
    /// <summary>Where <paramref name="behavior"/> runs in the chain (0 = outermost), or -1.</summary>
    public static int Position(IReadOnlyList<Type> behaviors, Type behavior)
    {
        for (var i = 0; i < behaviors.Count; i++)
        {
            if (behaviors[i] == behavior)
                return i;
        }

        return -1;
    }

    public IEnumerable<string> FindProblems(KotoStartupContext context)
    {
        // A container that cannot answer the question is left alone; the built-in one can.
        if (context.Services.GetService<IServiceProviderIsService>() is not { } registered)
            yield break;

        var hasUnitOfWork = registered.IsService(typeof(IUnitOfWork));
        var hasTransactions = settings.Behaviors.Contains(typeof(TransactionBehavior<,>));

        if (hasTransactions && !hasUnitOfWork)
        {
            yield return
                "AddTransactionBehavior() wraps every command in an IUnitOfWork transaction, but no IUnitOfWork is registered. " +
                "AddKotoEFCore<TContext>() and AddKotoMarten(...) register one; with a hand-written unit of work call " +
                "services.AddScoped<IUnitOfWork, YourUnitOfWork>(). If commands should not run in a transaction, remove AddTransactionBehavior().";
        }

        var logging = Position(settings.Behaviors, typeof(LoggingBehavior<,>));
        var transaction = Position(settings.Behaviors, typeof(TransactionBehavior<,>));
        if (logging > transaction && transaction >= 0)
        {
            yield return
                "LoggingBehavior runs inside TransactionBehavior: a command that fails to commit or is repeated after a " +
                "conflict is logged as if it had run once. Behaviors run in the order they are added, across every " +
                "AddKotoApplication call; add them in one call: o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior().";
        }

        if (hasUnitOfWork && !hasTransactions)
        {
            yield return
                "an IUnitOfWork is registered, but commands do not run in a transaction: every command would answer success " +
                "and nothing is committed. Add AddTransactionBehavior() to AddKotoApplication(o => o.AddLoggingBehavior()" +
                ".AddValidationBehavior().AddTransactionBehavior(), …): the behavior is what commits a command.";
        }
    }
}

/// <summary>
/// Every handler, every projection of a read model and the behaviors around a handler can be built: reads their constructors and follows registered
/// implementations down, so a missing registration (<c>ILogger&lt;&gt;</c> without <c>AddLogging()</c>, a repository, a
/// client) stops the start instead of the first command that needs it. Nothing is constructed: a service that reads
/// the request in its constructor (a current user) is checked outside a request without being called.
/// </summary>
internal sealed class HandlerDependenciesCheck(KotoApplicationSettings settings) : IKotoStartupCheck
{
    public IEnumerable<string> FindProblems(KotoStartupContext context)
    {
        var requests = context.RequestTypes
            .Where(r => settings.HandlerCheckedAssemblies.Contains(r.Assembly))
            .ToArray();
        if (context.Services.GetService<IServiceProviderIsService>() is not { } registered)
            yield break;

        var graph = new ServiceGraph(registered, settings.Services);
        var needsLogging = false;
        foreach (var handler in DomainEventHandlers().Concat(ReadModelProjections()))
        {
            if (graph.MissingFor(handler) is not { } missing)
                continue;
            needsLogging |= missing.Contains("Microsoft.Extensions.Logging.ILogger", StringComparison.Ordinal);
            yield return $"{handler.FullName}: {missing}";
        }

        foreach (var request in requests)
        {
            if (RequestTypes.Contract(request) is not { } contract)
                continue;

            string? problem;
            if (!registered.IsService(contract.Handler))
            {
                problem = $"{ServiceGraph.Name(contract.Handler)} is not registered";
            }
            else
            {
                problem = graph.Implementations(contract.Handler).Select(graph.MissingFor).FirstOrDefault(p => p is not null)
                    ?? Behaviors(request, contract.Response).Select(graph.MissingFor).FirstOrDefault(p => p is not null);
            }

            if (problem is null)
                continue;
            needsLogging |= problem.Contains("Microsoft.Extensions.Logging.ILogger", StringComparison.Ordinal);
            yield return $"{request.FullName}: {problem}";
        }

        if (needsLogging)
            yield return "AddLoggingBehavior() writes through ILogger<T>: call services.AddLogging() (the generic host does it for you).";
    }

    // The domain event handlers AddKotoApplication registered from the checked assemblies.
    private IEnumerable<Type> DomainEventHandlers() =>
        (settings.Services ?? Enumerable.Empty<ServiceDescriptor>())
            .Where(d => d.ServiceType.IsGenericType
                        && d.ServiceType.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>)
                        && d.ImplementationType is { } type
                        && settings.HandlerCheckedAssemblies.Contains(type.Assembly))
            .Select(d => d.ImplementationType!)
            .Distinct();

    // The projections of read models AddKotoApplication registered from the checked assemblies, each as itself.
    private IEnumerable<Type> ReadModelProjections() =>
        (settings.Services ?? Enumerable.Empty<ServiceDescriptor>())
            .Where(d => !d.IsKeyedService
                        && d.ImplementationType is { } type
                        && d.ServiceType == type
                        && ServiceCollectionExtensions.IsReadModelProjection(type)
                        && settings.HandlerCheckedAssemblies.Contains(type.Assembly))
            .Select(d => d.ImplementationType!)
            .Distinct();

    private IEnumerable<Type> Behaviors(Type request, Type response)
    {
        foreach (var behavior in settings.Behaviors)
        {
            Type closed;
            try
            {
                closed = behavior.MakeGenericType(request, response);
            }
            catch (ArgumentException)
            {
                continue;   // constraints do not fit this request: the container skips it too
            }

            yield return closed;
        }
    }
}
