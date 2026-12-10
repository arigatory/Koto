using FastEndpoints;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Base endpoint for result-bearing commands where the HTTP request DTO differs from the dispatched
/// command. Override <see cref="ToCommand"/> to build the command from the bound request <em>and</em>
/// server-side endpoint context (<c>User</c>, <c>Route&lt;T&gt;()</c>, headers) so that server-derived
/// fields (user id, tenant id, …) never appear in the request contract.
/// Success answers 200 with the <typeparamref name="TResult"/> itself; a failure the envelope.
/// </summary>
/// <typeparam name="TRequest">The HTTP request model (what the client sends).</typeparam>
/// <typeparam name="TCommand">The dispatched command type.</typeparam>
/// <typeparam name="TResult">The result type, the body of a success.</typeparam>
public abstract class MappedCommandEndpoint<TRequest, TCommand, TResult> : Endpoint<TRequest, TResult>
    where TRequest : notnull
    where TCommand : notnull, App.ICommand<TResult>
{
    /// <summary>Builds the dispatched command from the bound request and endpoint context.</summary>
    protected abstract TCommand ToCommand(TRequest request);

    /// <inheritdoc/>
    public sealed override Task HandleAsync(TRequest req, CancellationToken ct) =>
        this.SendDispatchAsync(Resolve<App.ICqrsDispatcher>().SendAsync<TResult>(ToCommand(req), ct), ct);
}

/// <summary>
/// Base endpoint for void commands where the HTTP request DTO differs from the dispatched command.
/// Override <see cref="ToCommand"/> to build the command from the bound request <em>and</em> server-side
/// endpoint context (<c>User</c>, <c>Route&lt;T&gt;()</c>, headers).
/// Success answers 204 without a body; a failure the envelope.
/// </summary>
/// <typeparam name="TRequest">The HTTP request model (what the client sends).</typeparam>
/// <typeparam name="TCommand">The dispatched command type.</typeparam>
public abstract class MappedCommandEndpoint<TRequest, TCommand> : Endpoint<TRequest>
    where TRequest : notnull
    where TCommand : notnull, App.ICommand
{
    /// <summary>Builds the dispatched command from the bound request and endpoint context.</summary>
    protected abstract TCommand ToCommand(TRequest request);

    /// <inheritdoc/>
    public sealed override Task HandleAsync(TRequest req, CancellationToken ct) =>
        this.SendDispatchAsync(Resolve<App.ICqrsDispatcher>().SendAsync(ToCommand(req), ct), ct);
}
