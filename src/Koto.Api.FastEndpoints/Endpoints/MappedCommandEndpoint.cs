using FastEndpoints;
using Koto.Api.AspNetCore;
using Koto.Application;
using Koto.Domain;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Base endpoint for result-bearing commands where the HTTP request DTO differs from the dispatched
/// command. Override <see cref="ToCommand"/> to build the command from the bound request <em>and</em>
/// server-side endpoint context (<c>User</c>, <c>Route&lt;T&gt;()</c>, headers) so that server-derived
/// fields (user id, tenant id, …) never appear in the request contract.
/// Success answers 200 with the <typeparamref name="TResult"/> itself; a failure the envelope. The steps around the
/// command are those of <see cref="CommandEndpoint{TCommand,TResult}"/>; <see cref="CheckAsync"/> gets the built command.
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

    /// <inheritdoc cref="CommandEndpoint{TCommand}.CheckAsync"/>
    protected virtual Task<AppResult> CheckAsync(TCommand command, CancellationToken ct) => CommandSteps.Passed;

    /// <inheritdoc cref="CommandEndpoint{TCommand}.AfterAsync"/>
    protected virtual Task AfterAsync(TCommand command, AppResult<TResult> result, CancellationToken ct) => Task.CompletedTask;

    /// <inheritdoc/>
    public sealed override async Task HandleAsync(TRequest req, CancellationToken ct)
    {
        var command = ToCommand(req);
        var check = await CheckAsync(command, ct).ConfigureAwait(false);
        if (check.IsFailure)
        {
            await this.SendAppResultAsync(check, ct).ConfigureAwait(false);
            return;
        }

        var result = await Resolve<ICqrsDispatcher>().SendAsync<TResult>(command, ct).ConfigureAwait(false);
        await this.RunAfterAsync(() => AfterAsync(command, result, ct)).ConfigureAwait(false);
        await this.SendAppResultAsync(result, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Base endpoint for void commands where the HTTP request DTO differs from the dispatched command.
/// Override <see cref="ToCommand"/> to build the command from the bound request <em>and</em> server-side
/// endpoint context (<c>User</c>, <c>Route&lt;T&gt;()</c>, headers).
/// Success answers 204 without a body; a failure the envelope. The steps around the command are those of
/// <see cref="CommandEndpoint{TCommand}"/>; <see cref="CheckAsync"/> gets the built command.
/// </summary>
/// <typeparam name="TRequest">The HTTP request model (what the client sends).</typeparam>
/// <typeparam name="TCommand">The dispatched command type.</typeparam>
public abstract class MappedCommandEndpoint<TRequest, TCommand> : Endpoint<TRequest>
    where TRequest : notnull
    where TCommand : notnull, App.ICommand
{
    /// <summary>Builds the dispatched command from the bound request and endpoint context.</summary>
    protected abstract TCommand ToCommand(TRequest request);

    /// <inheritdoc cref="CommandEndpoint{TCommand}.CheckAsync"/>
    protected virtual Task<AppResult> CheckAsync(TCommand command, CancellationToken ct) => CommandSteps.Passed;

    /// <inheritdoc cref="CommandEndpoint{TCommand}.AfterAsync"/>
    protected virtual Task AfterAsync(TCommand command, AppResult result, CancellationToken ct) => Task.CompletedTask;

    /// <inheritdoc/>
    public sealed override async Task HandleAsync(TRequest req, CancellationToken ct)
    {
        var command = ToCommand(req);
        var check = await CheckAsync(command, ct).ConfigureAwait(false);
        if (check.IsFailure)
        {
            await this.SendAppResultAsync(check, ct).ConfigureAwait(false);
            return;
        }

        var result = await Resolve<ICqrsDispatcher>().SendAsync(command, ct).ConfigureAwait(false);
        await this.RunAfterAsync(() => AfterAsync(command, result, ct)).ConfigureAwait(false);
        await this.SendAppResultAsync(result, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// <see cref="CommandEndpoint{TCommand,TOutcome,TResult}"/> for a request DTO that differs from the dispatched command:
/// <see cref="ToCommand"/> builds the command, <see cref="Answer"/> says what the client hears for each outcome.
/// </summary>
/// <typeparam name="TRequest">The HTTP request model (what the client sends).</typeparam>
/// <typeparam name="TCommand">The dispatched command type.</typeparam>
/// <typeparam name="TOutcome">The base of the command's outcomes.</typeparam>
/// <typeparam name="TResult">The body of a success, or <see cref="NoBody"/> for 204.</typeparam>
public abstract class MappedCommandEndpoint<TRequest, TCommand, TOutcome, TResult> : Endpoint<TRequest, TResult>
    where TRequest : notnull
    where TCommand : notnull, App.ICommand<TOutcome>
    where TOutcome : Outcome
{
    /// <summary>Builds the dispatched command from the bound request and endpoint context.</summary>
    protected abstract TCommand ToCommand(TRequest request);

    /// <inheritdoc cref="CommandEndpoint{TCommand}.CheckAsync"/>
    protected virtual Task<AppResult> CheckAsync(TCommand command, CancellationToken ct) => CommandSteps.Passed;

    /// <inheritdoc cref="CommandEndpoint{TCommand,TOutcome,TResult}.AfterAsync"/>
    protected virtual Task AfterAsync(TCommand command, AppResult<TOutcome> result, CancellationToken ct) => Task.CompletedTask;

    /// <inheritdoc cref="CommandEndpoint{TCommand,TOutcome,TResult}.Answer"/>
    protected abstract AppResult<TResult> Answer(TOutcome outcome);

    /// <inheritdoc/>
    public sealed override async Task HandleAsync(TRequest req, CancellationToken ct)
    {
        var command = ToCommand(req);
        var check = await CheckAsync(command, ct).ConfigureAwait(false);
        if (check.IsFailure)
        {
            await this.SendAppResultAsync(check, ct).ConfigureAwait(false);
            return;
        }

        var result = await Resolve<ICqrsDispatcher>().SendAsync<TOutcome>(command, ct).ConfigureAwait(false);
        await this.RunAfterAsync(() => AfterAsync(command, result, ct)).ConfigureAwait(false);
        await this.SendAppResultAsync(result.IsSuccess ? Answer(result.Value) : AppResult<TResult>.Failure(result.Errors), ct)
            .ConfigureAwait(false);
    }
}
