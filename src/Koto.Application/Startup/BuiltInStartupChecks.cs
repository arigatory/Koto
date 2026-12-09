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

/// <summary>A unit of work and the transaction behavior go together, in both directions.</summary>
internal sealed class TransactionWiringCheck(KotoApplicationSettings settings) : IKotoStartupCheck
{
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

        if (hasUnitOfWork && !hasTransactions && !settings.CommandsRunWithoutTransactions)
        {
            yield return
                "an IUnitOfWork is registered, but commands do not run in a transaction: every command would answer success " +
                "and nothing is committed. Add AddTransactionBehavior() to AddKotoApplication(o => o.AddLoggingBehavior()" +
                ".AddValidationBehavior().AddTransactionBehavior(), …). If the unit of work is committed some other way " +
                "(Wolverine's AutoApplyTransactions, by hand), say so: o.WithoutTransactions().";
        }
    }
}

/// <summary>
/// Every handler and the behaviors around it can be built: resolves each of them once in a scope, so a missing
/// registration (<c>ILogger&lt;&gt;</c> without <c>AddLogging()</c>, a repository, a client) stops the start
/// instead of the first command that needs it.
/// </summary>
internal sealed class HandlerDependenciesCheck(KotoApplicationSettings settings) : IKotoStartupCheck
{
    public IEnumerable<string> FindProblems(KotoStartupContext context)
    {
        var requests = context.RequestTypes
            .Where(r => settings.HandlerCheckedAssemblies.Contains(r.Assembly))
            .ToArray();
        if (requests.Length == 0)
            yield break;

        var problems = new List<string>();
        var needsLogging = false;
        using (var scope = context.Services.GetRequiredService<IServiceScopeFactory>().CreateScope())
        {
            foreach (var request in requests)
            {
                if (RequestTypes.Contract(request) is not { } contract)
                    continue;
                try
                {
                    scope.ServiceProvider.GetRequiredService(contract.Handler);
                    _ = scope.ServiceProvider
                        .GetServices(typeof(IPipelineBehavior<,>).MakeGenericType(request, contract.Response))
                        .ToArray();
                }
                catch (InvalidOperationException ex)
                {
                    problems.Add($"{request.FullName}: {ex.Message}");
                    needsLogging |= ex.Message.Contains("Microsoft.Extensions.Logging.ILogger", StringComparison.Ordinal);
                }
            }
        }

        foreach (var problem in problems)
            yield return problem;
        if (needsLogging)
            yield return "AddLoggingBehavior() writes through ILogger<T>: call services.AddLogging() (the generic host does it for you).";
    }
}
