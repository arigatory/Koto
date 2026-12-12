using Wolverine;

namespace Koto.Tests.Shared;

internal static class TestWolverine
{
    /// <summary>
    /// The durability agent of a test host checks its node and its scheduled messages every few hundred milliseconds
    /// instead of every few seconds. The mode stays Balanced and nothing else changes: a scheduled retry, a replayed
    /// dead letter or a recovered envelope is handled the same way, only sooner.
    /// </summary>
    public static WolverineOptions PollOften(this WolverineOptions opts)
    {
        opts.Durability.FirstHealthCheckExecution = TimeSpan.FromMilliseconds(100);
        opts.Durability.HealthCheckPollingTime = TimeSpan.FromMilliseconds(500);
        opts.Durability.ScheduledJobFirstExecution = TimeSpan.FromMilliseconds(100);
        opts.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(250);
        return opts;
    }
}
