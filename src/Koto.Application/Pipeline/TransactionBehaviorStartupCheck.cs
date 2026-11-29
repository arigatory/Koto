using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Application;

/// <summary>
/// Runs when the host starts: <c>AddTransactionBehavior()</c> without a registered <see cref="IUnitOfWork"/>
/// stops the application with a message that says what to register, instead of failing on the first command
/// with a container error. Registered by <c>AddKotoApplication</c> only when the behavior is enabled.
/// </summary>
internal sealed class TransactionBehaviorStartupCheck(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A container that cannot answer the question is left alone; the built-in one can.
        if (services.GetService<IServiceProviderIsService>() is { } registered && !registered.IsService(typeof(IUnitOfWork)))
        {
            throw new InvalidOperationException(
                "Koto: AddTransactionBehavior() wraps every command in an IUnitOfWork transaction, but no IUnitOfWork is registered. " +
                "AddKotoEFCore<TContext>() and AddKotoMarten(...) register one; with a hand-written unit of work call " +
                "services.AddScoped<IUnitOfWork, YourUnitOfWork>(). If commands should not run in a transaction, remove AddTransactionBehavior().");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
