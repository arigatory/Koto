using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Runtime.Handlers;

namespace Koto.Testing.Integration;

/// <summary>Builds the code of every Wolverine handler while the test host starts.</summary>
public static class WolverineHandlersOnStartExtensions
{
    /// <summary>
    /// Builds the code of every Wolverine handler while the test host starts (Wolverine docs, Testing). Wolverine builds
    /// a handler on its first message: a dependency it cannot generate code for (a service the container builds with a
    /// factory, which Wolverine 6 refuses to resolve by service location) then fails that message, and with it the
    /// message goes to the dead letter queue. With this the test host does not start, whichever handler it is and
    /// whatever the order of the registrations.
    /// </summary>
    public static IServiceCollection CompileWolverineHandlersOnStart(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IHostedService, WolverineHandlersOnStart>();
        return services;
    }
}

/// <summary>
/// After every hosted service has started (Wolverine's runtime among them), asks Wolverine for the handler of each
/// message type it knows; a handler whose code cannot be generated stops the start with the reason.
/// </summary>
internal sealed class WolverineHandlersOnStart(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<HandlerGraph>() is not { } handlers)
            return Task.CompletedTask;

        var failures = new List<string>();
        foreach (var chain in handlers.Chains)
        {
            try
            {
                handlers.HandlerFor(chain.MessageType);
            }
            catch (NoHandlerForEndpointException)
            {
                // A message type with only sticky handlers is built per endpoint, on its first message.
            }
            catch (Exception ex)
            {
                failures.Add($"{chain.MessageType.FullName}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "Koto: Wolverine cannot build the code of these handlers, so each would fail on its first message:\n - " +
                string.Join("\n - ", failures) +
                "\nA service the container builds with a factory is resolved by service location: " +
                "opts.CodeGeneration.AlwaysUseServiceLocationFor<TService>() in UseWolverine, or a registration by type.");
        }

        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
