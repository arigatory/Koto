using System.Collections.Concurrent;
using System.Diagnostics;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Hands the domain events of a commit to their <see cref="IDomainEventHandler{TEvent}"/>s in the transaction of the
/// commit, before it commits (ADR-040). A unit of work calls <see cref="DispatchAsync"/> inside its open transaction;
/// <c>EfCoreUnitOfWork</c>, <c>MartenUnitOfWork</c> and the in-memory unit of work of <c>Koto.Testing</c> do, and a
/// hand-written unit of work must too. Registered per scope by <c>AddKotoApplication</c> and the storage packages.
/// </summary>
public sealed class DomainEventDispatcher
{
    /// <summary>
    /// How many rounds a commit may take: handlers change aggregates, those raise new events, their handlers run in the
    /// next round. A longer chain is a cycle (A → B → A), and the commit stops with an exception that names it.
    /// </summary>
    public const int MaxRounds = 10;

    private static readonly ConcurrentDictionary<Type, Handlers> HandlersByEvent = new();

    private readonly IServiceProvider _services;

    /// <summary>Creates the dispatcher over the scope's services, where the handlers are resolved.</summary>
    public DomainEventDispatcher(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    /// <summary>
    /// Runs the rounds of a commit. Each round calls <paramref name="saveAndTakeRaised"/>, which writes the changes
    /// made so far into the open transaction (so a handler sees them in its queries too) and returns the events the
    /// aggregates raised since the last call, taking them off the aggregates; then every handler of every event runs.
    /// The rounds end when no new event was raised.
    /// </summary>
    /// <param name="saveAndTakeRaised">The unit of work's step: save without committing, take the raised events.</param>
    /// <param name="ct">The command's cancellation token.</param>
    /// <exception cref="DomainEventRefusedException">A handler answered with errors; the command must roll back.</exception>
    /// <exception cref="InvalidOperationException">The events kept raising new ones for <see cref="MaxRounds"/> rounds.</exception>
    public async Task DispatchAsync(
        Func<CancellationToken, Task<IReadOnlyList<IDomainEvent>>> saveAndTakeRaised,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(saveAndTakeRaised);

        var chain = new List<string>();
        var handled = 0;
        for (var round = 1; ; round++)
        {
            var raised = await saveAndTakeRaised(ct).ConfigureAwait(false);
            if (raised.Count == 0)
                break;
            chain.Add(string.Join(" + ", raised.Select(e => e.GetType().Name).Distinct()));
            if (round > MaxRounds)
            {
                throw new InvalidOperationException(
                    $"Koto: domain events kept raising new ones for {MaxRounds} rounds, which is a cycle: " +
                    $"{string.Join(" → ", chain)}. A handler must not change an aggregate in a way that raises the event " +
                    "that started the chain again.");
            }

            foreach (var domainEvent in raised)
                handled += await HandleAsync(domainEvent, ct).ConfigureAwait(false);
        }

        if (chain.Count > 0 && Activity.Current is { } span)
        {
            span.SetTag("koto.domain_events.rounds", chain.Count);
            span.SetTag("koto.domain_events.handlers", handled);
        }
    }

    private async Task<int> HandleAsync(IDomainEvent domainEvent, CancellationToken ct)
    {
        var handlers = HandlersByEvent.GetOrAdd(domainEvent.GetType(), Handlers.For);
        var count = 0;
        foreach (var handler in _services.GetServices(handlers.Service))
        {
            if (handler is null)
                continue;
            count++;
            AppResult result;
            var outer = RunningCommand.EnterHandler($"{handler.GetType().Name}, the handler of {domainEvent.GetType().Name}");
            try
            {
                result = await handlers.Invoke(handler, domainEvent, ct).ConfigureAwait(false);
            }
            finally
            {
                RunningCommand.LeaveHandler(outer);
            }

            if (result.IsFailure)
                throw new DomainEventRefusedException(handler.GetType(), domainEvent, result.Errors);
        }

        return count;
    }

    /// <summary>The service type of an event's handlers and a typed call, built once per event type.</summary>
    private sealed record Handlers(Type Service, Func<object, IDomainEvent, CancellationToken, Task<AppResult>> Invoke)
    {
        public static Handlers For(Type eventType)
        {
            var invoke = typeof(Handlers)
                .GetMethod(nameof(InvokeTyped), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .MakeGenericMethod(eventType)
                .CreateDelegate<Func<object, IDomainEvent, CancellationToken, Task<AppResult>>>();
            return new Handlers(typeof(IDomainEventHandler<>).MakeGenericType(eventType), invoke);
        }

        private static Task<AppResult> InvokeTyped<TEvent>(object handler, IDomainEvent domainEvent, CancellationToken ct)
            where TEvent : IDomainEvent =>
            ((IDomainEventHandler<TEvent>)handler).HandleAsync((TEvent)domainEvent, ct);
    }
}

/// <summary>
/// A <see cref="IDomainEventHandler{TEvent}"/> refused the event, so the command that raised it is refused: the unit of
/// work rolls back everything the command did. <c>TransactionBehavior</c> answers the command with <see cref="Errors"/>;
/// a direct <c>IUnitOfWork.CommitAsync</c> gets this exception.
/// </summary>
public sealed class DomainEventRefusedException : Exception
{
    /// <summary>Creates the exception for the refusal of <paramref name="handler"/>.</summary>
    public DomainEventRefusedException(Type handler, IDomainEvent domainEvent, ErrorList<EnrichedError> errors)
        : base($"{handler?.Name} refused {domainEvent?.GetType().Name} with {string.Join(", ", errors.Select(e => e.Code))}; " +
               "the command is refused and nothing of it is saved.")
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(domainEvent);
        Handler = handler;
        DomainEvent = domainEvent;
        Errors = errors;
    }

    /// <summary>The handler that refused.</summary>
    public Type Handler { get; }

    /// <summary>The event it refused.</summary>
    public IDomainEvent DomainEvent { get; }

    /// <summary>Its errors: the answer of the command.</summary>
    public ErrorList<EnrichedError> Errors { get; }
}
