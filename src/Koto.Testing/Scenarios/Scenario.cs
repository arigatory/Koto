using System.Text;
using AwesomeAssertions.Execution;
using Koto.Application;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Scenarios;

/// <summary>
/// A story told in commands and queries: each step goes through the real pipeline (validation, behaviors, handler)
/// and its outcome is checked on the spot. Rules that are right one by one can still contradict each other — only a
/// sequence of steps shows it:
/// <code>
/// var shop = new Scenario(services.BuildServiceProvider());
///
/// var ann = await shop.Succeeds(new RegisterCustomerCommand("ann@example.com"));
/// await shop.Fails&lt;EmailAlreadyRegistered&gt;(new RegisterCustomerCommand("Ann@Example.com"));
/// var order = await shop.Succeeds(new PlaceOrderCommand(ann, [new("Green tea", 2)]));
/// </code>
/// When a step goes differently, the test fails with every step so far and how each one ended.
/// </summary>
public sealed class Scenario
{
    private readonly Func<Func<ICqrsDispatcher, Task<IResultBase>>, Task<IResultBase>> _dispatch;
    private readonly List<string> _story = [];

    /// <summary>
    /// Plays the steps through the <see cref="ICqrsDispatcher"/> of <paramref name="services"/>, each in a scope of its
    /// own, the way every HTTP request or message gets one.
    /// </summary>
    public Scenario(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _dispatch = async send =>
        {
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
                return await send(scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()).ConfigureAwait(false);
        };
    }

    /// <summary>Plays the steps through <paramref name="dispatcher"/>.</summary>
    public Scenario(ICqrsDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        _dispatch = send => send(dispatcher);
    }

    /// <summary>Sends <paramref name="command"/>; the test fails unless it succeeds.</summary>
    public async Task Succeeds(ICommand command, CancellationToken ct = default) =>
        _ = await Succeeds<AppResult>(command, async dispatcher => await dispatcher.SendAsync(command, ct).ConfigureAwait(false)).ConfigureAwait(false);

    /// <summary>Sends <paramref name="command"/>; the test fails unless it succeeds. Returns its value for the next steps.</summary>
    public async Task<T> Succeeds<T>(ICommand<T> command, CancellationToken ct = default)
    {
        var result = await Succeeds<AppResult<T>>(command, async dispatcher => await dispatcher.SendAsync(command, ct).ConfigureAwait(false)).ConfigureAwait(false);
        return result.IsSuccess ? result.Value : default!;
    }

    /// <summary>Asks <paramref name="query"/>; the test fails unless it succeeds. Returns the answer.</summary>
    public async Task<T> Succeeds<T>(IQuery<T> query, CancellationToken ct = default)
    {
        var result = await Succeeds<AppResult<T>>(query, async dispatcher => await dispatcher.QueryAsync(query, ct).ConfigureAwait(false)).ConfigureAwait(false);
        return result.IsSuccess ? result.Value : default!;
    }

    /// <summary>
    /// Sends <paramref name="command"/>; the test fails unless one of its errors is the rule <typeparamref name="TError"/>
    /// (looked up inside an enriched error too). Returns that error, so its data can be checked.
    /// </summary>
    public Task<TError> Fails<TError>(ICommandBase command, CancellationToken ct = default)
        where TError : Error =>
        Fails<TError>((object)command, ct);

    /// <summary>Asks <paramref name="query"/>; the test fails unless one of its errors is the rule <typeparamref name="TError"/>.</summary>
    public Task<TError> Fails<TError>(IQueryBase query, CancellationToken ct = default)
        where TError : Error =>
        Fails<TError>((object)query, ct);

    /// <summary>Sends <paramref name="command"/>; the test fails unless one of its errors has <paramref name="code"/>.</summary>
    public Task Fails(ICommandBase command, string code, CancellationToken ct = default) => Fails((object)command, code, ct);

    /// <summary>Asks <paramref name="query"/>; the test fails unless one of its errors has <paramref name="code"/>.</summary>
    public Task Fails(IQueryBase query, string code, CancellationToken ct = default) => Fails((object)query, code, ct);

    /// <summary>The story so far: one numbered line per step with its outcome.</summary>
    public override string ToString() => string.Join("\n", _story);

    // ── Steps ──────────────────────────────────────────────────────────────────

    private async Task<TResult> Succeeds<TResult>(object request, Func<ICqrsDispatcher, Task<TResult>> send)
        where TResult : IResultBase
    {
        var result = (TResult)await Play(request, async dispatcher => await send(dispatcher).ConfigureAwait(false)).ConfigureAwait(false);
        if (result.IsFailure)
            Fail($"Step {_story.Count} was expected to succeed, but it failed with {Describe(result.Errors[0])}.");
        return result;
    }

    private async Task<TError> Fails<TError>(object request, CancellationToken ct)
        where TError : Error
    {
        var result = await Play(request, dispatcher => Send(dispatcher, request, ct)).ConfigureAwait(false);
        var expected = typeof(TError).Name;
        if (result.IsSuccess)
            Fail($"Step {_story.Count} was expected to fail with {expected}, but it succeeded.");
        else if (result.Errors.Select(Find<TError>).FirstOrDefault(error => error is not null) is { } found)
            return found;
        else
            Fail($"Step {_story.Count} was expected to fail with {expected}, but it failed with {Describe(result.Errors)}.");
        return null!;
    }

    private async Task Fails(object request, string code, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        var result = await Play(request, dispatcher => Send(dispatcher, request, ct)).ConfigureAwait(false);
        if (result.IsSuccess)
            Fail($"Step {_story.Count} was expected to fail with {code}, but it succeeded.");
        else if (result.Errors.All(error => error.Code != code))
            Fail($"Step {_story.Count} was expected to fail with {code}, but it failed with {Describe(result.Errors)}.");
    }

    private async Task<IResultBase> Play(object request, Func<ICqrsDispatcher, Task<IResultBase>> send)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await _dispatch(send).ConfigureAwait(false);
        var outcome = result.IsSuccess
            ? "succeeded"
            : "failed: " + string.Join(", ", result.Errors.Select(error => error.Code));
        _story.Add($"{_story.Count + 1}. {request} → {outcome}");
        return result;
    }

    // A step that only has to fail: its result type is known at run time only.
    private static async Task<IResultBase> Send(ICqrsDispatcher dispatcher, object request, CancellationToken ct)
    {
        if (request is ICommand command)
            return await dispatcher.SendAsync(command, ct).ConfigureAwait(false);

        var (contract, method) = request is IQueryBase
            ? (typeof(IQuery<>), nameof(ICqrsDispatcher.QueryAsync))
            : (typeof(ICommand<>), nameof(ICqrsDispatcher.SendAsync));
        var resultType = request.GetType().GetInterfaces()
            .Single(type => type.IsGenericType && type.GetGenericTypeDefinition() == contract)
            .GetGenericArguments()[0];
        var send = typeof(ICqrsDispatcher).GetMethods()
            .Single(candidate => candidate.Name == method && candidate.IsGenericMethodDefinition)
            .MakeGenericMethod(resultType);
        var task = (Task)send.Invoke(dispatcher, [request, ct])!;
        await task.ConfigureAwait(false);
        return (IResultBase)task.GetType().GetProperty(nameof(Task<int>.Result))!.GetValue(task)!;
    }

    private void Fail(string what)
    {
        var message = new StringBuilder(what).Append("\n\nThe story so far:\n").Append(ToString()).ToString();
        AssertionChain.GetOrCreate().FailWith(message.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
    }

    // A handler's error is an EnrichedError around the domain error: look through the wrapper.
    private static TError? Find<TError>(Error error)
        where TError : Error =>
        error as TError ?? (error is EnrichedError enriched ? Find<TError>(enriched.Inner) : null);

    private static string Describe(IEnumerable<Error> errors) => string.Join(", ", errors.Select(Describe));

    private static string Describe(Error error)
    {
        var rule = error is EnrichedError enriched && error.GetType() == typeof(EnrichedError) ? enriched.Inner : error;
        return $"{error.Code} ({rule.GetType().Name})";
    }
}
