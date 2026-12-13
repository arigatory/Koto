using System.Reflection;
using Koto.Domain;

namespace Koto.Application;

/// <summary>
/// Finds commands and queries that are wired incorrectly among scanned types: no handler, more than one,
/// a result wrapper declared as the result type, a nullable result, or a query handler that takes the unit of work or
/// asks for a refresh of a read model.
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
        foreach (var request in scannedTypes.Where(RequestTypes.IsRequest))
        {
            if (!handlersByRequest.TryGetValue(request, out var handlers))
                problems.Add($"{request.FullName}: no handler");
            else if (handlers.Count > 1)
                problems.Add($"{request.FullName}: {handlers.Count} handlers ({string.Join(", ", handlers.Select(h => h.Name))})");

            if (ResultWrapperProblem(request) is { } wrapper)
                problems.Add(wrapper);
            else if (handlers is { Count: 1 } && NullableResultProblem(request, handlers[0]) is { } nullable)
                problems.Add(nullable);
        }

        // Driven by the handlers, not by the scanned requests: a query may be declared in a contracts project.
        foreach (var (request, handlers) in handlersByRequest)
            problems.AddRange(handlers.Select(h => WritingQueryProblem(request, h)).OfType<string>());

        return problems;
    }

    // A query handler with the unit of work can write and commit by itself: no transaction, no repeat after a conflict.
    private static string? WritingQueryProblem(Type request, Type handler)
    {
        if (!typeof(IQueryBase).IsAssignableFrom(request))
            return null;

        var parameters = handler.GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => p.ParameterType)
            .ToArray();
        if (parameters.FirstOrDefault(typeof(IUnitOfWork).IsAssignableFrom) is { } unitOfWork)
        {
            return $"{request.FullName}: {handler.Name} takes {unitOfWork.Name}, and a query that writes is a command: declare " +
                   "the request as ICommand<TValue> with an ICommandHandler (AddTransactionBehavior() commits it), or remove " +
                   "the parameter if the query only reads.";
        }

        // Nothing commits after a query, so a refresh asked for there would never run.
        return parameters.Any(typeof(IReadModels).IsAssignableFrom)
            ? $"{request.FullName}: {handler.Name} takes IReadModels, and a query changes nothing a read model shows: a " +
              "refresh asked for there would never run, since nothing commits after a query. Ask for it where the change " +
              "is made, in the handler of the command or in a handler of its domain event, and let the query only read."
            : null;
    }

    // IQuery<OrderDto?> compiles, but AppResult never carries null: "nothing there" is an error of the catalog.
    private static string? NullableResultProblem(Type request, Type handler)
    {
        var contract = handler.GetInterfaces().FirstOrDefault(i => IsHandlerInterface(i) && i.GetGenericArguments()[0] == request);
        if (contract is null || contract.GetGenericArguments().Length < 2)
            return null;

        var result = contract.GetGenericArguments()[1];
        var nullable = Nullable.GetUnderlyingType(result) is not null;
        if (!nullable && !result.IsValueType)
        {
            // Task<AppResult<T?>> HandleAsync(...): the annotation lives on the implementing method.
            var method = handler.GetInterfaceMap(contract).TargetMethods[0];
            var returned = new NullabilityInfoContext().Create(method.ReturnParameter);
            nullable = returned.GenericTypeArguments is [{ GenericTypeArguments: [{ ReadState: NullabilityState.Nullable }] }];
        }

        if (!nullable)
            return null;

        var bare = Friendly(Nullable.GetUnderlyingType(result) ?? result);
        return $"{request.FullName}: declares a nullable result ({bare}?) — AppResult answers with a value or with errors, " +
               $"never with null. When there may be nothing, return a typed error of the catalog " +
               $"(record OrderNotFound(Guid OrderId) : Error(\"shop.order.not-found\", …), 404) or a value that can be empty " +
               $"(a list, a DTO with a flag), and declare the bare type: {bare}";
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

    private static bool IsHandlerInterface(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() is { } def &&
        (def == typeof(ICommandHandler<>) ||
         def == typeof(ICommandHandler<,>) ||
         def == typeof(IQueryHandler<,>));
}
