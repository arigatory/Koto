using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Application;

/// <summary>
/// The refreshes asked for in this scope and not yet run: <see cref="IReadModels"/> of the scope, emptied by
/// <see cref="DomainEventDispatcher"/> at the commit. A request belongs to the attempt of the command it was made in:
/// the next attempt (a repeat after a lost race, the next command of the scope) starts with none.
/// </summary>
internal sealed class ReadModelRequests(IServiceProvider services) : IReadModels
{
    private readonly IServiceProviderIsService? _registered = services.GetService<IServiceProviderIsService>();
    private readonly Dictionary<(Type Projection, Type Key), Requested> _requested = [];

    // The attempt the requests were made in; null outside the transaction of a command.
    private object? _attempt;

    // The projection that runs now, while the commit refreshes its read models.
    private Type? _refreshing;

    // The attempt whose commit has refreshed its read models already: what is asked for in it now would never run.
    private object? _refreshed;

    public void Refresh<TProjection, TKey>(TKey key)
        where TProjection : IReadModelProjection<TKey>
        where TKey : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_refreshing is { } running)
        {
            throw new InvalidOperationException(
                $"Koto: {typeof(TProjection).Name} was asked to refresh {key} while the read models of this commit are " +
                $"being refreshed ({running.Name} runs). A projection does not ask for a refresh: the projections of a " +
                "commit run once each. Ask where the change is made: in the handler of the command or in a handler of " +
                "its domain event.");
        }

        if (_registered?.IsService(typeof(TProjection)) == false)
            throw NotRegistered(typeof(TProjection));

        // Asked where no commit will run it: better an exception here than a row that silently stays as it was.
        if (RunningCommand.OutsideItsTransaction is { } where)
        {
            throw new InvalidOperationException(
                $"Koto: {typeof(TProjection).Name} was asked to refresh {key} {where}, outside the transaction of the " +
                "command, and no commit would run it: a refresh belongs to the attempt of the command it is asked in. " +
                "Ask in the handler of the command or in a handler of its domain event.");
        }

        if (_refreshed is { } attempt && ReferenceEquals(attempt, RunningCommand.Attempt))
        {
            throw new InvalidOperationException(
                $"Koto: {typeof(TProjection).Name} was asked to refresh {key} after the read models of this commit were " +
                "refreshed, and nothing would run it. Ask in the handler of the command or in a handler of its domain " +
                "event, before the commit.");
        }

        ForgetAnotherAttempt();
        if (!_requested.TryGetValue((typeof(TProjection), typeof(TKey)), out var requested))
            _requested[(typeof(TProjection), typeof(TKey))] = requested = new Requested<TProjection, TKey>();
        ((Requested<TProjection, TKey>)requested).Keys.Add(key);
    }

    /// <summary>What was asked for, in the order of the projections' full names; the scope has no requests after it.</summary>
    public IReadOnlyList<Requested> Take()
    {
        ForgetAnotherAttempt();
        if (_requested.Count == 0)
            return [];

        Requested[] taken =
        [
            .. _requested.Values
                .OrderBy(requested => requested.Projection.FullName, StringComparer.Ordinal)
                .ThenBy(requested => requested.Key.FullName, StringComparer.Ordinal),
        ];
        _requested.Clear();
        return taken;
    }

    /// <summary>The projection that runs now; <c>null</c> when none does.</summary>
    public void Refreshing(Type? projection) => _refreshing = projection;

    /// <summary>The commit is over, whatever its outcome: nothing of it is left for the next one of the scope.</summary>
    public void Forget()
    {
        _requested.Clear();
        _refreshing = null;
        _refreshed = RunningCommand.Attempt;
    }

    // A repeat of the command runs in the same scope: what the attempt that lost the race asked for is not asked
    // for any more.
    private void ForgetAnotherAttempt()
    {
        var attempt = RunningCommand.Attempt;
        if (ReferenceEquals(attempt, _attempt))
            return;
        _requested.Clear();
        _attempt = attempt;
    }

    internal static InvalidOperationException NotRegistered(Type projection) =>
        new($"Koto: {projection.Name} is not registered, so the read model it keeps would never be refreshed. " +
            "AddKotoApplication registers the projections of the assemblies it scans: pass the assembly of " +
            $"{projection.Name} to it, or register it yourself (services.AddScoped<{projection.Name}>(); for an " +
            "interface, with its implementation).");

    /// <summary>The keys one projection was asked for.</summary>
    internal abstract class Requested(Type projection, Type key)
    {
        public Type Projection { get; } = projection;

        public Type Key { get; } = key;

        public abstract int Count { get; }

        /// <summary>One name per key, the same in every process: what a unit of work locks.</summary>
        public abstract IEnumerable<string> LockNames { get; }

        public abstract Task<AppResult> RefreshAsync(IServiceProvider services, CancellationToken ct);
    }

    private sealed class Requested<TProjection, TKey>() : Requested(typeof(TProjection), typeof(TKey))
        where TProjection : IReadModelProjection<TKey>
        where TKey : notnull
    {
        public HashSet<TKey> Keys { get; } = [];

        public override int Count => Keys.Count;

        public override IEnumerable<string> LockNames => Keys.Select(key => $"{Projection.FullName}/{TextOf(key)}");

        // The same text for the same key in every request and every process: a key that holds a date or a number
        // would otherwise be written as the culture of the request writes it, and two requests would lock two names.
        private static string TextOf(TKey key)
        {
            var culture = CultureInfo.CurrentCulture;
            if (ReferenceEquals(culture, CultureInfo.InvariantCulture))
                return key.ToString() ?? string.Empty;

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            try
            {
                return key.ToString() ?? string.Empty;
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        public override Task<AppResult> RefreshAsync(IServiceProvider services, CancellationToken ct)
        {
            var projection = services.GetService<TProjection>() ?? throw NotRegistered(typeof(TProjection));
            return projection.RefreshAsync(Keys, ct);
        }
    }
}
