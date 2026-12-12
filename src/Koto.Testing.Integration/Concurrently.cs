using Koto.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Integration;

/// <summary>
/// Sends many commands at the same moment, each in its own DI scope, the way parallel HTTP requests or
/// several replicas reach the service. The test for an invariant under load is one call and one assertion:
/// <code>
/// var results = await Concurrently.SendAsync(services, 20, _ => new Withdraw(accountId, 7));
/// (await BalanceOf(accountId)).Should().BeGreaterThanOrEqualTo(0);
/// </code>
/// </summary>
public static class Concurrently
{
    /// <summary>
    /// Sends <paramref name="count"/> commands made by <paramref name="command"/> (it gets the index) in parallel,
    /// each through the <see cref="ICqrsDispatcher"/> of a new scope, released together. Returns the results in
    /// index order; an exception from any command is rethrown, because a conflict should be a result.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    public static async Task<IReadOnlyList<AppResult<TResult>>> SendAsync<TResult>(
        IServiceProvider services, int count, Func<int, ICommand<TResult>> command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(command);
        return await RunAsync(services, count, (dispatcher, i) => dispatcher.SendAsync(command(i), ct)).ConfigureAwait(false);
    }

    /// <summary>The same for commands without a value.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    public static async Task<IReadOnlyList<AppResult>> SendAsync(
        IServiceProvider services, int count, Func<int, ICommand> command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(command);
        return await RunAsync(services, count, (dispatcher, i) => dispatcher.SendAsync(command(i), ct)).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<T>> RunAsync<T>(
        IServiceProvider services, int count, Func<ICqrsDispatcher, int, Task<T>> send)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = Enumerable.Range(0, count).Select(async i =>
        {
            await start.Task.ConfigureAwait(false);
            var scope = services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
                return await send(scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>(), i).ConfigureAwait(false);
        }).ToArray();

        start.SetResult();
        return await Task.WhenAll(running).ConfigureAwait(false);
    }
}
