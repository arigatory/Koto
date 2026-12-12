using FastEndpoints;
using Koto.Api.AspNetCore;
using Koto.Application;
using Koto.Domain;
using App = Koto.Application;

namespace Koto.Api.FastEndpoints.Endpoints;

/// <summary>
/// Base endpoint for commands without a value. The command type is the request model; success answers 204 without a
/// body, a failure the classified status with the Koto <see cref="Envelope{T}"/>.
/// Subclasses implement <c>Configure</c>, and the steps around the command when the HTTP boundary has work of its own
/// (<see cref="CheckAsync"/> before it, <see cref="AfterAsync"/> after it). Use
/// <see cref="MappedCommandEndpoint{TRequest,TCommand}"/> when the command carries server-derived fields that must not
/// be bound from the request.
/// </summary>
/// <typeparam name="TCommand">The command type; also used as the HTTP request model.</typeparam>
public abstract class CommandEndpoint<TCommand> : Endpoint<TCommand>
    where TCommand : notnull, App.ICommand
{
    /// <summary>
    /// The step before the command, at the HTTP boundary: a limit by the client's address, a place taken in a queue. A
    /// refusal is the answer and the command is not sent. Nothing here may change the database: that is the command's job.
    /// </summary>
    protected virtual Task<AppResult> CheckAsync(TCommand command, CancellationToken ct) => CommandSteps.Passed;

    /// <summary>
    /// The step after the command, before the answer is sent: it sees the command and its result, a success or a
    /// refusal. The command has already committed, so an exception here is logged as an error and the answer stays.
    /// It does not run when <see cref="CheckAsync"/> refused or the command threw.
    /// </summary>
    protected virtual Task AfterAsync(TCommand command, AppResult result, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Checks, dispatches the bound command, runs the step after it and answers.</summary>
    public sealed override async Task HandleAsync(TCommand req, CancellationToken ct)
    {
        var check = await CheckAsync(req, ct).ConfigureAwait(false);
        if (check.IsFailure)
        {
            await this.SendAppResultAsync(check, ct).ConfigureAwait(false);
            return;
        }

        var result = await Resolve<ICqrsDispatcher>().SendAsync(req, ct).ConfigureAwait(false);
        await this.RunAfterAsync(() => AfterAsync(req, result, ct)).ConfigureAwait(false);
        await this.SendAppResultAsync(result, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Base endpoint for commands that return a result: success answers 200 with the <typeparamref name="TResult"/>
/// itself, a failure the classified status with the Koto <see cref="Envelope{T}"/>.
/// Subclasses implement <c>Configure</c>, and the steps around the command when the HTTP boundary has work of its own
/// (<see cref="CheckAsync"/> before it, <see cref="AfterAsync"/> after it). Use
/// <see cref="MappedCommandEndpoint{TRequest,TCommand,TResult}"/> when the command carries server-derived fields that
/// must not be bound from the request. A command whose result is an <see cref="Outcome"/> takes
/// <see cref="CommandEndpoint{TCommand,TOutcome,TResult}"/>: an outcome is not an answer.
/// </summary>
/// <typeparam name="TCommand">The command type; also used as the HTTP request model.</typeparam>
/// <typeparam name="TResult">The result type, the body of a success.</typeparam>
public abstract class CommandEndpoint<TCommand, TResult> : Endpoint<TCommand, TResult>
    where TCommand : notnull, App.ICommand<TResult>
{
    /// <inheritdoc cref="CommandEndpoint{TCommand}.CheckAsync"/>
    protected virtual Task<AppResult> CheckAsync(TCommand command, CancellationToken ct) => CommandSteps.Passed;

    /// <inheritdoc cref="CommandEndpoint{TCommand}.AfterAsync"/>
    protected virtual Task AfterAsync(TCommand command, AppResult<TResult> result, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Checks, dispatches the bound command, runs the step after it and answers.</summary>
    public sealed override async Task HandleAsync(TCommand req, CancellationToken ct)
    {
        var check = await CheckAsync(req, ct).ConfigureAwait(false);
        if (check.IsFailure)
        {
            await this.SendAppResultAsync(check, ct).ConfigureAwait(false);
            return;
        }

        var result = await Resolve<ICqrsDispatcher>().SendAsync<TResult>(req, ct).ConfigureAwait(false);
        await this.RunAfterAsync(() => AfterAsync(req, result, ct)).ConfigureAwait(false);
        await this.SendAppResultAsync(result, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Base endpoint for a command that succeeds with an <see cref="Outcome"/>: every ending of it commits, and
/// <see cref="Answer"/> says what the client hears for each — the <typeparamref name="TResult"/> with 200,
/// <see cref="NoBody"/> for 204, or an error with its envelope. A refusal of the command itself is answered as it is.
/// <code>
/// public sealed class SignInEndpoint : CommandEndpoint&lt;SignInCommand, SignInOutcome, TokenPairDto&gt;
/// {
///     public override void Configure() => Post("/sign-in");
///
///     protected override AppResult&lt;TokenPairDto&gt; Answer(SignInOutcome outcome) => outcome switch
///     {
///         SignedIn signedIn => signedIn.Tokens.ToDto(),
///         WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
///         _ => throw Outcome.Unanswered(outcome),
///     };
/// }
/// </code>
/// The compiler checks that <see cref="Answer"/> names every outcome (KOTO009).
/// </summary>
/// <typeparam name="TCommand">The command type; also used as the HTTP request model.</typeparam>
/// <typeparam name="TOutcome">The base of the command's outcomes.</typeparam>
/// <typeparam name="TResult">The body of a success, or <see cref="NoBody"/> for 204.</typeparam>
public abstract class CommandEndpoint<TCommand, TOutcome, TResult> : Endpoint<TCommand, TResult>
    where TCommand : notnull, App.ICommand<TOutcome>
    where TOutcome : Outcome
{
    /// <inheritdoc cref="CommandEndpoint{TCommand}.CheckAsync"/>
    protected virtual Task<AppResult> CheckAsync(TCommand command, CancellationToken ct) => CommandSteps.Passed;

    /// <summary>
    /// The step after the command, before <see cref="Answer"/>: it sees the command and its outcome, or its refusal.
    /// The command has already committed, so an exception here is logged as an error and the answer stays.
    /// It does not run when <see cref="CheckAsync"/> refused or the command threw.
    /// </summary>
    protected virtual Task AfterAsync(TCommand command, AppResult<TOutcome> result, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// What the client hears for <paramref name="outcome"/>: a value, <see cref="NoBody"/>, or an error. Only a
    /// mapping — no calls, no state: the steps belong to <see cref="CheckAsync"/> and <see cref="AfterAsync"/>.
    /// </summary>
    protected abstract AppResult<TResult> Answer(TOutcome outcome);

    /// <summary>Checks, dispatches the bound command, runs the step after it and answers the outcome.</summary>
    public sealed override async Task HandleAsync(TCommand req, CancellationToken ct)
    {
        var check = await CheckAsync(req, ct).ConfigureAwait(false);
        if (check.IsFailure)
        {
            await this.SendAppResultAsync(check, ct).ConfigureAwait(false);
            return;
        }

        var result = await Resolve<ICqrsDispatcher>().SendAsync<TOutcome>(req, ct).ConfigureAwait(false);
        await this.RunAfterAsync(() => AfterAsync(req, result, ct)).ConfigureAwait(false);
        await this.SendAppResultAsync(result.IsSuccess ? Answer(result.Value) : AppResult<TResult>.Failure(result.Errors), ct)
            .ConfigureAwait(false);
    }
}
