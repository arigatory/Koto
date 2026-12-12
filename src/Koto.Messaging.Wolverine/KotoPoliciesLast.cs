using Koto.Messaging.Wolverine.Consuming;
using Koto.Messaging.Wolverine.Middleware;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.ErrorHandling;

namespace Koto.Messaging.Wolverine;

/// <summary>
/// What Koto adds to Wolverine after the service has said everything: the configuration of <c>UseWolverine</c>,
/// <c>ConfigureWolverine</c> and the extensions are applied by then (Wolverine applies async extensions when its runtime
/// starts, before it builds the handlers). Registered once by <c>UseKotoInProcessMessaging</c>.
/// </summary>
internal sealed class KotoPoliciesLast(IServiceCollection registrations) : IAsyncWolverineExtension
{
    // Koto.Infrastructure.Http registers it; read by name, because this package does not reference that one.
    private const string ServiceHttpClientRegistration = "Koto.Infrastructure.Http.ServiceHttpClientRegistration";

    public ValueTask Configure(WolverineOptions options)
    {
        // A client of AddServiceHttpClient is built by a factory, which Wolverine 6 refuses to inline: a consumer that
        // took one failed on its first message and went to the dead letter queue. Read here, when every registration
        // is made, so the order of AddServiceHttpClient and UseWolverine does not matter.
        foreach (var client in ServiceHttpClientInterfaces(registrations))
            options.CodeGeneration.AlwaysUseServiceLocationFor(client);

        // Wolverine handlers send commands; they do not touch storage (ADR-042). Checked while Wolverine builds its
        // handlers, before any listener starts; after the service's own middleware policies, so their classes count too.
        options.Policies.Add(new StorageInWolverineHandlersCheck(registrations));
        // What the check cannot follow (a service built by a factory) is stopped at the write: every handler marks its
        // flow, and storage refuses a save in it outside the transaction of a command. Added after the service's own
        // middleware and put first into the handler's code, so that middleware runs inside the mark too.
        options.Policies.Add(new WolverineHandlerFlowPolicy());
        // A consumer logs its own failed attempts; Wolverine's line for them is Debug.
        options.Policies.Add(new ConsumerFailureLog());

        // Without a policy Wolverine moves a message to dead letter right after the first exception — and with
        // subscriptions to several sources the race "the prerequisite event has not been handled yet" is a normal
        // situation: the message must be RETRIED, not lost. Fast inline retries absorb short races; delayed ones cover
        // long tails (with a durable queue they also survive a restart); dead letter comes only after all attempts.
        // Wolverine takes the first rule that matches: a handler's own rule (static Configure(HandlerChain)) comes
        // first, then the service-wide rules in the order they were added. This one matches every exception, so it is
        // added last: a service-wide rule for an exception type wins wherever the service wrote it (owner decision 5).
        options.Policies.OnException<Exception>()
            .RetryWithCooldown(
                TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3))
            .Then.ScheduleRetry(
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60))
            .Then.MoveToErrorQueue();

        return ValueTask.CompletedTask;
    }

    private static IEnumerable<Type> ServiceHttpClientInterfaces(IServiceCollection registrations) =>
        registrations
            .Where(d => d.ServiceType.FullName == ServiceHttpClientRegistration && d.ImplementationInstance is not null)
            .Select(d => (Type)d.ServiceType.GetProperty("Interface")!.GetValue(d.ImplementationInstance)!)
            .Distinct();
}
