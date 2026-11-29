using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// Finds commands and queries that are wired incorrectly among scanned types: no handler, more than one,
/// or a result wrapper declared as the result type.
/// </summary>
internal static class HandlerRegistrationValidator
{
    public static IReadOnlyList<string> FindProblems(IReadOnlyCollection<Type> scannedTypes)
    {
        var handlersByRequest = new Dictionary<Type, List<Type>>();
        foreach (var type in scannedTypes)
        {
            foreach (var iface in type.GetInterfaces().Where(IsHandlerInterface))
            {
                var request = iface.GetGenericArguments()[0];
                if (!handlersByRequest.TryGetValue(request, out var handlers))
                    handlersByRequest[request] = handlers = [];
                handlers.Add(type);
            }
        }

        var problems = new List<string>();
        foreach (var request in scannedTypes.Where(IsRequestType))
        {
            if (!handlersByRequest.TryGetValue(request, out var handlers))
                problems.Add($"{request.FullName}: no handler");
            else if (handlers.Count > 1)
                problems.Add($"{request.FullName}: {handlers.Count} handlers ({string.Join(", ", handlers.Select(h => h.Name))})");

            if (ResultWrapperProblem(request) is { } wrapper)
                problems.Add(wrapper);
        }

        return problems;
    }

    // ICommand<Result<OrderId>> compiles, but the handler would then return AppResult<Result<OrderId>>.
    private static string? ResultWrapperProblem(Type request)
    {
        foreach (var contract in request.GetInterfaces().Where(i => i.IsGenericType))
        {
            var definition = contract.GetGenericTypeDefinition();
            var isCommand = definition == typeof(ICommand<>);
            if (!isCommand && definition != typeof(IQuery<>))
                continue;

            var declared = contract.GetGenericArguments()[0];
            if (!typeof(IResultBase).IsAssignableFrom(declared))
                continue;

            var marker = isCommand ? "ICommand" : "IQuery";
            var bare = declared.IsGenericType
                ? $"{marker}<{Friendly(declared.GetGenericArguments()[0])}>"
                : isCommand ? "ICommand (no type argument)" : "IQuery<TValue>";
            return $"{request.FullName}: declares {Friendly(declared)} as its result — the handler wraps the value in AppResult itself; " +
                   $"declare the bare type: {bare}";
        }

        return null;
    }

    private static string Friendly(Type type)
    {
        if (!type.IsGenericType)
            return type.Name;
        var name = type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Friendly))}>";
    }

    private static bool IsRequestType(Type type) =>
        !type.IsAbstract && !type.IsInterface && !type.IsGenericTypeDefinition
        && (typeof(ICommandBase).IsAssignableFrom(type) || typeof(IQueryBase).IsAssignableFrom(type));

    private static bool IsHandlerInterface(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() is { } def &&
        (def == typeof(ICommandHandler<>) ||
         def == typeof(ICommandHandler<,>) ||
         def == typeof(IQueryHandler<,>));
}
