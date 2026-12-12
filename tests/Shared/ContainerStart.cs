using DotNet.Testcontainers.Containers;

namespace Koto.Tests.Shared;

/// <summary>The container the tests of this assembly need did not start, after every attempt.</summary>
internal sealed class ContainerStartException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Starts a test container, and starts it again when that fails: on a loaded machine Ryuk or Docker miss their
/// timeouts, or a port is taken between the choice and the bind, and the next attempt succeeds. When every attempt
/// fails, <see cref="Failure"/> holds one readable reason, which <see cref="DockerTestFramework"/> reports once for the
/// assembly.
/// </summary>
internal static class ContainerStart
{
    // Four attempts, 22 s of pauses in all: long enough for a spike of load to pass, short enough that a Docker which is
    // simply not running is reported soon.
    private static readonly TimeSpan[] Pauses = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    // A wait strategy has no time limit of its own. Kafka needed 66 s on a loaded machine.
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromMinutes(3);

    public static ContainerStartException? Failure { get; private set; }

    /// <param name="what">The name for the messages: "Postgres", "Kafka".</param>
    /// <param name="build">Builds a new container: a container whose start failed is not started again.</param>
    public static async Task<T> RunAsync<T>(string what, Func<T> build)
        where T : IContainer
    {
        for (var attempt = 1; ; attempt++)
        {
            if (Failure is { } known)
                throw known;

            T? container = default;
            try
            {
                SimulatedFailure(attempt);
                container = build();
                using var timeout = new CancellationTokenSource(AttemptTimeout);
                await container.StartAsync(timeout.Token);
                return container;
            }
            catch (Exception error)
            {
                await RemoveAsync(container);
                if (attempt > Pauses.Length)
                {
                    throw Failure = new ContainerStartException(
                        $"The {what} container of the tests did not start after {attempt} attempts.\n" +
                        "Check: is Docker running (`docker info`)? Is the machine overloaded (Ryuk and the container miss " +
                        "their timeouts then)?\n" +
                        "Then run again: scripts/test-all.sh, or dotnet test tests/<project>. Tests without Docker: " +
                        "scripts/test-fast.sh --all.\n" +
                        $"Last error: {error.GetBaseException().Message}",
                        error);
                }

                Console.Error.WriteLine(
                    $"{what} container: attempt {attempt} failed ({error.GetBaseException().Message}), " +
                    $"next one in {Pauses[attempt - 1].TotalSeconds:0} s.");
                await Task.Delay(Pauses[attempt - 1]);
            }
        }
    }

    // To see the retries and the report without breaking Docker: KOTO_TESTS_FAIL_CONTAINER_STARTS=<n> fails the first
    // n attempts of every container.
    private static void SimulatedFailure(int attempt)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("KOTO_TESTS_FAIL_CONTAINER_STARTS"), out var failures)
            && attempt <= failures)
            throw new InvalidOperationException($"Simulated failure of attempt {attempt} (KOTO_TESTS_FAIL_CONTAINER_STARTS).");
    }

    private static async Task RemoveAsync(IContainer? container)
    {
        if (container is null)
            return;
        try
        {
            await container.DisposeAsync();
        }
        catch (Exception error)
        {
            // The reason to report is why it did not start, not why the leftover did not go.
            Console.Error.WriteLine($"A container that did not start was not removed: {error.Message}");
        }
    }
}
