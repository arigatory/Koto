using System.Collections.Concurrent;
using System.Diagnostics;
using Koto.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// Hands the domain events of a commit to their <see cref="IDomainEventHandler{TEvent}"/>s in the transaction of the
/// commit, before it commits (ADR-040), and then refreshes the read models the command asked for
/// (<see cref="IReadModels"/>, ADR-045). A unit of work calls <see cref="DispatchAsync(Func{CancellationToken, Task{IReadOnlyList{IDomainEvent}}}, CancellationToken)"/>
/// inside its open transaction; <c>EfCoreUnitOfWork</c>, <c>MartenUnitOfWork</c> and the in-memory unit of work of
/// <c>Koto.Testing</c> do, and a hand-written unit of work must too. Registered per scope by <c>AddKotoApplication</c>
/// and the storage packages.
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
    /// <para>
    /// Then every <see cref="IReadModelProjection{TKey}"/> the commit was asked to refresh runs once with all its
    /// keys, in the order of the projections' full type names, and <paramref name="saveAndTakeRaised"/> is called once
    /// more to write what they wrote; it must return no events, since a projection does not change aggregates. When
    /// the call returns, the scope holds no requests, whatever the outcome.
    /// </para>
    /// </summary>
    /// <param name="saveAndTakeRaised">The unit of work's step: save without committing, take the raised events.</param>
    /// <param name="ct">The command's cancellation token.</param>
    /// <exception cref="DomainEventRefusedException">A handler answered with errors; the command must roll back.</exception>
    /// <exception cref="ReadModelRefusedException">A projection answered with errors; the command must roll back.</exception>
    /// <exception cref="InvalidOperationException">
    /// The events kept raising new ones for <see cref="MaxRounds"/> rounds, or a projection changed an aggregate.
    /// </exception>
    public Task DispatchAsync(
        Func<CancellationToken, Task<IReadOnlyList<IDomainEvent>>> saveAndTakeRaised,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(saveAndTakeRaised);
        return RunAsync(saveAndTakeRaised, lockReadModels: null, ct);
    }

    /// <summary>
    /// <see cref="DispatchAsync(Func{CancellationToken, Task{IReadOnlyList{IDomainEvent}}}, CancellationToken)"/> for a
    /// unit of work that can lock: before the projections run, <paramref name="lockReadModels"/> gets one name per
    /// (projection, key) of the commit, sorted, and holds a lock on each until the transaction ends. A second command
    /// that refreshes one of these keys waits there for the first to commit, and its projection then reads what the
    /// first left; without the lock each would build the row without the other's change, and the later commit would
    /// keep a row that misses one. Koto's units of work pass theirs (two seconds in all, then the attempt loses the
    /// race). The names are the same in every process: the projection's full type name, a slash, the key's
    /// <c>ToString()</c>. Not called when nothing was asked for.
    /// </summary>
    /// <param name="saveAndTakeRaised">The unit of work's step: save without committing, take the raised events.</param>
    /// <param name="lockReadModels">Locks the given names, in their order, until the transaction ends.</param>
    /// <param name="ct">The command's cancellation token.</param>
    /// <exception cref="DomainEventRefusedException">A handler answered with errors; the command must roll back.</exception>
    /// <exception cref="ReadModelRefusedException">A projection answered with errors; the command must roll back.</exception>
    /// <exception cref="InvalidOperationException">
    /// The events kept raising new ones for <see cref="MaxRounds"/> rounds, or a projection changed an aggregate.
    /// </exception>
    public Task DispatchAsync(
        Func<CancellationToken, Task<IReadOnlyList<IDomainEvent>>> saveAndTakeRaised,
        Func<IReadOnlyList<string>, CancellationToken, Task> lockReadModels,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(saveAndTakeRaised);
        ArgumentNullException.ThrowIfNull(lockReadModels);
        return RunAsync(saveAndTakeRaised, lockReadModels, ct);
    }

    private async Task RunAsync(
        Func<CancellationToken, Task<IReadOnlyList<IDomainEvent>>> saveAndTakeRaised,
        Func<IReadOnlyList<string>, CancellationToken, Task>? lockReadModels,
        CancellationToken ct)
    {
        // Absent when the dispatcher is built by hand over services without AddKotoApplication: nothing can ask.
        var requests = _services.GetService<ReadModelRequests>();
        try
        {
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

            IReadOnlyList<ReadModelRequests.Requested> refreshed = requests is null
                ? []
                : await RefreshReadModelsAsync(requests, saveAndTakeRaised, lockReadModels, ct).ConfigureAwait(false);

            if (Activity.Current is { } span)
            {
                if (chain.Count > 0)
                {
                    span.SetTag("koto.domain_events.rounds", chain.Count);
                    span.SetTag("koto.domain_events.handlers", handled);
                }

                if (refreshed.Count > 0)
                {
                    span.SetTag("koto.read_models.projections", refreshed.Count);
                    span.SetTag("koto.read_models.keys", refreshed.Sum(each => each.Count));
                }
            }
        }
        finally
        {
            // A commit that failed leaves nothing for the next one of the scope.
            requests?.Forget();
        }
    }

    // The projections the commit was asked for, each once with all its keys; then one more save for what they wrote.
    private async Task<IReadOnlyList<ReadModelRequests.Requested>> RefreshReadModelsAsync(
        ReadModelRequests requests,
        Func<CancellationToken, Task<IReadOnlyList<IDomainEvent>>> saveAndTakeRaised,
        Func<IReadOnlyList<string>, CancellationToken, Task>? lockReadModels,
        CancellationToken ct)
    {
        var requested = requests.Take();
        if (requested.Count == 0)
            return requested;

        if (lockReadModels is not null)
        {
            // One order for every command, so two commits never wait for each other's keys in a circle.
            string[] names = [.. requested.SelectMany(each => each.LockNames).Distinct().Order(StringComparer.Ordinal)];
            await lockReadModels(names, ct).ConfigureAwait(false);
        }

        foreach (var each in requested)
        {
            AppResult result;
            var outer = RunningCommand.EnterHandler($"{each.Projection.Name}, a projection of a read model");
            requests.Refreshing(each.Projection);
            try
            {
                result = await each.RefreshAsync(_services, ct).ConfigureAwait(false);
            }
            finally
            {
                requests.Refreshing(null);
                RunningCommand.LeaveHandler(outer);
            }

            if (result.IsFailure)
                throw new ReadModelRefusedException(each.Projection, result.Errors);
        }

        var raised = await saveAndTakeRaised(ct).ConfigureAwait(false);
        if (raised.Count > 0)
        {
            throw new InvalidOperationException(
                $"Koto: {string.Join(", ", raised.Select(e => e.GetType().Name).Distinct())} raised while the read models " +
                $"of the commit were refreshed ({string.Join(", ", requested.Select(each => each.Projection.Name))}). A " +
                "projection writes its read model and does not change aggregates: no handler would hear their events. " +
                "Change the aggregate in the handler of the command or in a domain event handler, and let the " +
                "projection only read it.");
        }

        return requested;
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
