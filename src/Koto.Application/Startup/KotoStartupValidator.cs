using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Application;

/// <summary>Runs every <see cref="IKotoStartupCheck"/> once and stops the application when one finds a problem.</summary>
internal sealed class KotoStartupValidator(
    IServiceProvider services,
    KotoApplicationSettings settings,
    KotoApplicationAssemblies assemblies,
    IEnumerable<IKotoStartupCheck> checks)
{
#if NET9_0_OR_GREATER
    private readonly Lock _gate = new();
#else
    private readonly object _gate = new();
#endif
    private volatile bool _passed;
    private string? _failure;

    public void EnsureValid()
    {
        if (_passed)
            return;
        lock (_gate)
        {
            if (_passed)
                return;
            // A broken application stays broken: every dispatch answers with the same report, without running
            // the checks again.
            if (_failure is not null)
                throw new InvalidOperationException(_failure);

            var requestTypes = assemblies.Assemblies
                .SelectMany(AssemblyScanning.GetLoadableTypes)
                .Where(RequestTypes.IsRequest)
                .ToArray();
            var context = new KotoStartupContext(services, assemblies.Assemblies, settings.Behaviors, requestTypes);
            var problems = checks.SelectMany(check => check.FindProblems(context)).Distinct().ToList();
            if (problems.Count > 0)
            {
                _failure = "Koto: the application is not wired correctly:\n - " + string.Join("\n - ", problems);
                throw new InvalidOperationException(_failure);
            }

            _passed = true;
        }
    }
}

/// <summary>Runs the Koto start-up checks when the generic host starts.</summary>
internal sealed class KotoStartupHostedService(KotoStartupValidator validator) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        validator.EnsureValid();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Runs the Koto start-up checks in hosts without the generic host (consoles, workers, tests).</summary>
public static class KotoStartupExtensions
{
    /// <summary>
    /// Checks the Koto wiring now — the same checks the generic host runs at start and the dispatcher runs before
    /// its first command: a transaction behavior without a unit of work and the reverse, handler and behavior
    /// dependencies that cannot be resolved, and the checks other Koto packages add. Call it right after
    /// <c>BuildServiceProvider()</c> in a console or a test. Does nothing when <c>AddKotoApplication</c> was not called.
    /// </summary>
    /// <exception cref="InvalidOperationException">The wiring has problems; the message lists them with what to write instead.</exception>
    public static void ValidateKoto(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.GetService<KotoStartupValidator>()?.EnsureValid();
    }
}
