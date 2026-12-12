using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Koto.Analyzers;

/// <summary>
/// What a handler of a command or of a domain event must not do inside the command's transaction.
/// <list type="bullet">
/// <item><description><b>KOTO006</b> (error) — it sends a command: <c>ICqrsDispatcher.SendAsync</c>, or a dependency on
/// <c>ICqrsDispatcher</c>, itself or through a service it takes.</description></item>
/// <item><description><b>KOTO007</b> (warning) — a transactional one takes <c>HttpClient</c>, <c>IHttpClientFactory</c> or a
/// <c>ServiceHttpClient</c>: the call is repeated with the command and holds a pool connection while it waits.</description></item>
/// <item><description><b>KOTO008</b> (warning) — a transactional one takes a second connection: <c>DbDataSource</c>,
/// <c>DbConnection</c>, <c>IDbConnection</c>, <c>IDocumentStore</c>, <c>IDbContextFactory&lt;T&gt;</c> or a second
/// <c>DbContext</c> type. The command's own context is a <c>KotoDbContext</c> or the one its repository takes; next to
/// Koto's storage (<c>IRepository</c>, <c>IEventSourcedRepository</c>, <c>IUnitOfWork</c>) whose context is not in this
/// project, any other <c>DbContext</c> — a read model's — is a second one.</description></item>
/// </list>
/// Dependencies are followed through the constructors of the types of this project, an interface through its
/// implementations here. The types are known by name, so the analyzer needs no reference to EF Core, Marten or
/// Koto.Infrastructure.Http. Test projects are not checked: they build such handlers on purpose.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HandlerDependencyAnalyzer : DiagnosticAnalyzer
{
    /// <summary>Id of "A command sends a command".</summary>
    public const string NestedCommandId = "KOTO006";

    /// <summary>Id of "Another service is called inside the command's transaction".</summary>
    public const string CallInTransactionId = "KOTO007";

    /// <summary>Id of "A second connection next to the command's transaction".</summary>
    public const string SecondConnectionId = "KOTO008";

    private const string Category = "Koto";
    private const string HelpLink = "https://github.com/arigatory/Koto/blob/main/src/Koto.Domain/README.md#analyzers";
    private const int Depth = 4;

    private static readonly string[] TestFrameworks =
        ["xunit", "nunit.framework", "Microsoft.VisualStudio.TestPlatform.TestFramework", "MSTest.TestFramework", "TUnit.Core"];

    private static readonly DiagnosticDescriptor NestedCommand = new(
        NestedCommandId,
        "A command sends a command",
        messageFormat: "'{0}' {1}: a command never sends another command. Raise a domain event and react to it, move the " +
                       "shared logic into a domain or application service, or let the caller (an endpoint, a job, a consumer) " +
                       "send the commands one after another, each in its own transaction.",
        Category,
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A command is one transaction. A command sent from a command or from a handler of its domain event would " +
                     "nest a transaction inside it; the dispatcher refuses it at run time too.",
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor CallInTransaction = new(
        CallInTransactionId,
        "Another service is called inside the command's transaction",
        messageFormat: "'{0}' calls another service through '{1}' inside the command's transaction: when the command is " +
                       "retried after a conflict the call is made again, and the transaction holds a pool connection while " +
                       "it waits. Call the service before or after the command, or make the command an INonTransactionalCommand.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The transaction of a command lasts as long as its handler; a slow partner keeps a pool connection busy " +
                     "for as long as it answers.",
        helpLinkUri: HelpLink);

    private static readonly DiagnosticDescriptor SecondConnection = new(
        SecondConnectionId,
        "A second connection next to the command's transaction",
        messageFormat: "'{0}' opens a second connection through '{1}' next to the command's transaction: every such command " +
                       "holds two pool connections, and as many parallel commands as the pool has connections wait for each " +
                       "other until they fail. Read inside the command through the command's own connection and transaction: " +
                       "a repository, the command's DbContext or IDocumentSession.",
        Category,
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The command's transaction holds one connection for the whole handler; a second one from the same pool " +
                     "deadlocks the pool under load.",
        helpLinkUri: HelpLink);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(NestedCommand, CallInTransaction, SecondConnection);

    private enum Kind { Dispatcher, Http, Connection, Context, Storage }

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName("Koto.Application.ICqrsDispatcher") is null) return;
            if (start.Compilation.ReferencedAssemblyNames.Any(reference => TestFrameworks.Any(framework =>
                    reference.Name.StartsWith(framework, StringComparison.OrdinalIgnoreCase))))
                return;

            var implementations = new Lazy<ILookup<INamedTypeSymbol, INamedTypeSymbol>>(() => Implementations(start.Compilation));
            start.RegisterSymbolAction(c => CheckDependencies(c, implementations), SymbolKind.NamedType);
            start.RegisterOperationAction(CheckSend, OperationKind.Invocation);
        });
    }

    private static void CheckSend(OperationAnalysisContext context)
    {
        var call = (IInvocationOperation)context.Operation;
        if (call.TargetMethod.Name != "SendAsync" || !IsDispatcher(call.TargetMethod.ContainingType)) return;
        var handler = context.ContainingSymbol.ContainingType;
        if (handler is null || Handles(handler) is null) return;

        context.ReportDiagnostic(Diagnostic.Create(NestedCommand, call.Syntax.GetLocation(), handler.Name, "sends a command from inside a command"));
    }

    private static void CheckDependencies(SymbolAnalysisContext context, Lazy<ILookup<INamedTypeSymbol, INamedTypeSymbol>> implementations)
    {
        var handler = (INamedTypeSymbol)context.Symbol;
        if (handler.TypeKind != TypeKind.Class || Handles(handler) is not { } transactional) return;

        var contexts = new List<(Location Location, INamedTypeSymbol Context, IReadOnlyList<ITypeSymbol> Path)>();
        var storage = false;
        foreach (var parameter in handler.InstanceConstructors.SelectMany(constructor => constructor.Parameters))
        {
            // A record's copy constructor has no syntax of its own.
            if (parameter.DeclaringSyntaxReferences.Length == 0) continue;
            var location = parameter.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken).GetLocation();

            foreach (var (kind, path) in Reach(parameter.Type, implementations.Value))
            {
                var through = Through(path);
                switch (kind)
                {
                    case Kind.Dispatcher:
                        context.ReportDiagnostic(Diagnostic.Create(NestedCommand, location, handler.Name,
                            $"can send a command from inside a command through '{through}'"));
                        break;
                    case Kind.Http when transactional:
                        context.ReportDiagnostic(Diagnostic.Create(CallInTransaction, location, handler.Name, through));
                        break;
                    case Kind.Connection when transactional:
                        context.ReportDiagnostic(Diagnostic.Create(SecondConnection, location, handler.Name, through));
                        break;
                    case Kind.Context when transactional:
                        contexts.Add((location, (INamedTypeSymbol)path[path.Count - 1], path));
                        break;
                    case Kind.Storage:
                        storage = true;
                        break;
                }
            }
        }

        // The command's own context: a KotoDbContext, or the one its repository takes. Next to Koto's storage whose
        // context is out of sight, none of the others is; without either, the first one reached is.
        var own = contexts.FirstOrDefault(c => Derives(c.Context, "Koto.Infrastructure.EFCore", "KotoDbContext") || c.Path.Any(IsStorage)).Context
                  ?? (storage ? null : contexts.FirstOrDefault().Context);
        foreach (var (location, reached, path) in contexts)
        {
            if (!SymbolEqualityComparer.Default.Equals(own, reached))
                context.ReportDiagnostic(Diagnostic.Create(SecondConnection, location, handler.Name, Through(path)));
        }
    }

    private static string Through(IReadOnlyList<ITypeSymbol> path) =>
        string.Join("' → '", path.Select(type => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));

    // Whether the type handles a command or a domain event, and whether that runs in a transaction; null for any other type.
    private static bool? Handles(INamedTypeSymbol type)
    {
        bool? handles = null;
        foreach (var contract in type.AllInterfaces)
        {
            if (Is(contract, "Koto.Application", "IDomainEventHandler`1")) handles = true;
            else if (Is(contract, "Koto.Application", "ICommandHandler`1") || Is(contract, "Koto.Application", "ICommandHandler`2"))
                handles = (handles ?? false) || !contract.TypeArguments[0].AllInterfaces.Any(i => Is(i, "Koto.Application", "INonTransactionalCommand"));
        }

        return handles;
    }

    // What the dependency of this type reaches, each with the types it goes through. The first finding of each kind on a path.
    private static IEnumerable<(Kind Kind, IReadOnlyList<ITypeSymbol> Path)> Reach(
        ITypeSymbol type, ILookup<INamedTypeSymbol, INamedTypeSymbol> implementations)
    {
        var found = new List<(Kind, IReadOnlyList<ITypeSymbol>)>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        Walk(type, [type]);
        return found.GroupBy(f => f.Item1).Select(g => g.First());

        void Walk(ITypeSymbol current, List<ITypeSymbol> path)
        {
            if (!seen.Add(current) || path.Count > Depth) return;
            if (KindOf(current) is { } kind)
            {
                found.Add((kind, [.. path]));
                return;
            }

            var named = current as INamedTypeSymbol;
            var inSource = named is not null && named.Locations.Any(l => l.IsInSource);
            List<ITypeSymbol> next = named is null || !inSource ? []
                : named.TypeKind == TypeKind.Interface
                    ? implementations[named.OriginalDefinition].Select(implementation => (ITypeSymbol)implementation).ToList()
                    : named.InstanceConstructors.SelectMany(constructor => constructor.Parameters).Select(parameter => parameter.Type).ToList();
            // Koto's storage whose context is not in this project: a package's repository, or a port implemented elsewhere.
            if (IsStorage(current) && next.Count == 0)
            {
                found.Add((Kind.Storage, [.. path]));
                return;
            }

            foreach (var dependency in next)
                Walk(dependency, [.. path, dependency]);
        }
    }

    private static Kind? KindOf(ITypeSymbol type)
    {
        if (IsDispatcher(type)) return Kind.Dispatcher;
        if (Is(type, "System.Net.Http", "IHttpClientFactory") || Derives(type, "System.Net.Http", "HttpClient")
            || Derives(type, "Koto.Infrastructure.Http", "ServiceHttpClient"))
            return Kind.Http;
        if (Derives(type, "System.Data.Common", "DbDataSource") || Derives(type, "System.Data.Common", "DbConnection")
            || Is(type, "System.Data", "IDbConnection") || Is(type, "Marten", "IDocumentStore")
            || Is(type, "Microsoft.EntityFrameworkCore", "IDbContextFactory`1"))
            return Kind.Connection;
        if (Derives(type, "Microsoft.EntityFrameworkCore", "DbContext") && !Is(type, "Microsoft.EntityFrameworkCore", "DbContext"))
            return Kind.Context;
        return null;
    }

    // Koto's storage of a command: a repository, an event-sourced repository or the unit of work, or a type built on one.
    private static bool IsStorage(ITypeSymbol type) =>
        IsStorageContract(type) || type.AllInterfaces.Any(IsStorageContract);

    private static bool IsStorageContract(ITypeSymbol type) =>
        Is(type, "Koto.Application", "IRepository`2") || Is(type, "Koto.Application", "IEventSourcedRepository`2")
        || Is(type, "Koto.Application", "IUnitOfWork");

    private static bool IsDispatcher(ITypeSymbol? type) =>
        type is not null && (Is(type, "Koto.Application", "ICqrsDispatcher") || type.AllInterfaces.Any(i => Is(i, "Koto.Application", "ICqrsDispatcher")));

    private static bool Derives(ITypeSymbol type, string ns, string name)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (Is(current, ns, name)) return true;
        }

        return false;
    }

    private static bool Is(ITypeSymbol type, string ns, string metadataName) =>
        type.MetadataName == metadataName && type.ContainingNamespace?.ToDisplayString() == ns;

    // Interface → the classes of this project that implement it.
    private static ILookup<INamedTypeSymbol, INamedTypeSymbol> Implementations(Compilation compilation)
    {
        var pairs = new List<(INamedTypeSymbol Contract, INamedTypeSymbol Implementation)>();
        var namespaces = new Stack<INamespaceSymbol>([compilation.Assembly.GlobalNamespace]);
        var types = new Stack<INamedTypeSymbol>();
        while (namespaces.Count > 0)
        {
            var space = namespaces.Pop();
            foreach (var inner in space.GetNamespaceMembers()) namespaces.Push(inner);
            foreach (var type in space.GetTypeMembers()) types.Push(type);
        }

        while (types.Count > 0)
        {
            var type = types.Pop();
            foreach (var nested in type.GetTypeMembers()) types.Push(nested);
            if (type.TypeKind != TypeKind.Class || type.IsAbstract) continue;
            pairs.AddRange(type.AllInterfaces.Select(contract => (contract.OriginalDefinition, type)));
        }

        return pairs.ToLookup(pair => pair.Contract, pair => pair.Implementation, (IEqualityComparer<INamedTypeSymbol>)SymbolEqualityComparer.Default);
    }
}
