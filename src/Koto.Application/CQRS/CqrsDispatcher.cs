using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Default <see cref="ICqrsDispatcher"/> implementation. Resolves the handler and the
/// <see cref="IPipelineBehavior{TRequest,TResponse}"/> chain from DI using the CONCRETE
/// command/query type (so open-generic behaviors such as <c>ValidationBehavior&lt;,&gt;</c>
/// close over the actual command and can resolve e.g. <c>IValidator&lt;CreateUserCommand&gt;</c>).
/// Invoker construction is reflection-based but cached after the first call per type.
/// </summary>
public sealed class CqrsDispatcher : ICqrsDispatcher
{
    private static readonly ConcurrentDictionary<Type, VoidCommandInvoker> _voidInvokers = new();
    private static readonly ConcurrentDictionary<(Type, Type), object> _resultInvokers = new();
    private static readonly ConcurrentDictionary<(Type, Type), object> _queryInvokers = new();

    private readonly IServiceProvider _services;
    private bool _checked;

    /// <summary>Initializes the dispatcher with the application's service provider.</summary>
    public CqrsDispatcher(IServiceProvider services) => _services = services;

    // Hosts without the generic host never run the hosted check: the first dispatch runs it instead.
    private void EnsureWiringChecked()
    {
        if (_checked)
            return;
        _services.GetService<KotoStartupValidator>()?.EnsureValid();
        _checked = true;
    }

    /// <inheritdoc/>
    public async Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureWiringChecked();
        var invoker = _voidInvokers.GetOrAdd(command.GetType(), t =>
            (VoidCommandInvoker)Activator.CreateInstance(
                typeof(VoidCommandInvokerImpl<>).MakeGenericType(t))!);
        return await RunCommand(invoker, command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        EnsureWiringChecked();
        var invoker = (ResultCommandInvoker<TResult>)_resultInvokers.GetOrAdd(
            (command.GetType(), typeof(TResult)),
            key => Activator.CreateInstance(
                typeof(ResultCommandInvokerImpl<,>).MakeGenericType(key.Item1, key.Item2))!);
        return await RunCommand(invoker, command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        EnsureWiringChecked();
        var invoker = (QueryInvoker<TResult>)_queryInvokers.GetOrAdd(
            (query.GetType(), typeof(TResult)),
            key => Activator.CreateInstance(
                typeof(QueryInvokerImpl<,>).MakeGenericType(key.Item1, key.Item2))!);
        return await Observe(RequestTelemetry.Query, query.GetType(), invoker, query, ct).ConfigureAwait(false);
    }

    // A command never runs inside another command or a domain event handler (ADR-040): its transaction is its own.
    private async Task<TResponse> RunCommand<TCommand, TResponse>(
        Invoker<TCommand, TResponse> invoker, TCommand command, CancellationToken ct)
        where TCommand : notnull
        where TResponse : Koto.Domain.IResultBase
    {
        var commandType = command.GetType();
        var flow = RunningCommand.Enter(commandType);
        try
        {
            return await Observe(RequestTelemetry.Command, commandType, invoker, command, ct).ConfigureAwait(false);
        }
        finally
        {
            RunningCommand.Leave(flow);
        }
    }

    /// <summary>
    /// The span (<c>koto.command</c> / <c>koto.query</c>) and the metrics of one dispatch, see <see cref="KotoDiagnostics"/>.
    /// The pipeline starts inside the span, so behaviors and handlers are its children. The invoker and the request
    /// come as arguments: a closure over them would be allocated for every dispatch.
    /// </summary>
    private async Task<TResponse> Observe<TRequest, TResponse>(
        string kind, Type requestType, Invoker<TRequest, TResponse> invoker, TRequest request, CancellationToken ct)
        where TResponse : Koto.Domain.IResultBase
    {
        var startedAt = Stopwatch.GetTimestamp();
        using var activity = RequestTelemetry.Start(kind, requestType);
        try
        {
            var response = await invoker.InvokeAsync(request, _services, ct).ConfigureAwait(false);
            RequestTelemetry.Complete(activity, kind, requestType, startedAt, response);
            return response;
        }
        catch (Exception ex)
        {
            RequestTelemetry.Fail(activity, kind, requestType, startedAt, ex);
            throw;
        }
    }

    /// <summary>
    /// Builds the behavior→handler execution chain for a concrete request type.
    /// Behaviors run in registration order: the first registered behavior is outermost.
    /// </summary>
    private static Func<Task<TResponse>> BuildChain<TRequest, TResponse>(
        TRequest request,
        IServiceProvider services,
        Func<Task<TResponse>> handler,
        CancellationToken ct)
        where TRequest : notnull
    {
        var behaviors = services.GetServices<IPipelineBehavior<TRequest, TResponse>>().ToArray();
        var execute = handler;
        for (var i = behaviors.Length - 1; i >= 0; i--)
        {
            var behavior = behaviors[i];
            var next = execute;
            execute = () => behavior.HandleAsync(request, next, ct);
        }
        return execute;
    }

    // ── Invokers: close over the concrete request type once, then cached ──

    private abstract class Invoker<TRequest, TResponse>
    {
        public abstract Task<TResponse> InvokeAsync(TRequest request, IServiceProvider services, CancellationToken ct);
    }

    private abstract class VoidCommandInvoker : Invoker<ICommand, AppResult>;

    private sealed class VoidCommandInvokerImpl<TCommand> : VoidCommandInvoker
        where TCommand : ICommand
    {
        public override Task<AppResult> InvokeAsync(ICommand command, IServiceProvider services, CancellationToken ct)
        {
            var typed = (TCommand)command;
            var handler = services.GetRequiredService<ICommandHandler<TCommand>>();
            return BuildChain<TCommand, AppResult>(
                typed, services, () => handler.HandleAsync(typed, ct), ct)();
        }
    }

    private abstract class ResultCommandInvoker<TResult> : Invoker<ICommand<TResult>, AppResult<TResult>>;

    private sealed class ResultCommandInvokerImpl<TCommand, TResult> : ResultCommandInvoker<TResult>
        where TCommand : ICommand<TResult>
    {
        public override Task<AppResult<TResult>> InvokeAsync(ICommand<TResult> command, IServiceProvider services, CancellationToken ct)
        {
            var typed = (TCommand)command;
            var handler = services.GetRequiredService<ICommandHandler<TCommand, TResult>>();
            return BuildChain<TCommand, AppResult<TResult>>(
                typed, services, () => handler.HandleAsync(typed, ct), ct)();
        }
    }

    private abstract class QueryInvoker<TResult> : Invoker<IQuery<TResult>, AppResult<TResult>>;

    private sealed class QueryInvokerImpl<TQuery, TResult> : QueryInvoker<TResult>
        where TQuery : IQuery<TResult>
    {
        public override Task<AppResult<TResult>> InvokeAsync(IQuery<TResult> query, IServiceProvider services, CancellationToken ct)
        {
            var typed = (TQuery)query;
            var handler = services.GetRequiredService<IQueryHandler<TQuery, TResult>>();
            return BuildChain<TQuery, AppResult<TResult>>(
                typed, services, () => handler.HandleAsync(typed, ct), ct)();
        }
    }
}
