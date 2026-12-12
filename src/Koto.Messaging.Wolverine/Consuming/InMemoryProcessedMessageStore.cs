using System.Data.Common;
using Microsoft.Extensions.Options;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// In-memory <see cref="IProcessedMessageStore"/> for development and tests: the state lives in one process and is
/// lost on restart, and there is no database transaction to complete in, so the completion is written after the work
/// commits (at-least-once).
/// Outside the <c>Development</c> environment a service with consumers does not start with it unless
/// <see cref="KotoWolverineOptions.AllowInMemoryProcessedMessageStore"/> is set. Holds at most
/// <see cref="KotoWolverineOptions.InMemoryStoreCapacity"/> entries, dropping the oldest.
/// </summary>
public sealed class InMemoryProcessedMessageStore : IProcessedMessageStore
{
    private sealed class Entry(DateTimeOffset claimedAt, Guid holder)
    {
        public DateTimeOffset ClaimedAt { get; set; } = claimedAt;
        public Guid Holder { get; set; } = holder;
        public DateTimeOffset? CompletedAt { get; set; }
    }

    private readonly Dictionary<(string Consumer, Guid MessageId), Entry> _entries = [];
    private readonly Queue<(string Consumer, Guid MessageId)> _order = new();
    private readonly Lock _lock = new();
    private readonly TimeProvider _time;
    private readonly TimeSpan _window;
    private readonly TimeSpan _claimTimeout;
    private readonly int _capacity;

    /// <summary>Initializes the store with the windows and the capacity from <see cref="KotoWolverineOptions"/>.</summary>
    public InMemoryProcessedMessageStore(IOptions<KotoWolverineOptions> options, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _time = time ?? TimeProvider.System;
        _window = options.Value.IdempotencyWindow;
        _claimTimeout = options.Value.IdempotencyClaimTimeout;
        _capacity = options.Value.InMemoryStoreCapacity;
        ArgumentOutOfRangeException.ThrowIfLessThan(_capacity, 1, nameof(KotoWolverineOptions.InMemoryStoreCapacity));
    }

    /// <inheritdoc/>
    public TimeSpan ClaimTimeout => _claimTimeout;

    /// <summary>The number of entries held now.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    /// <inheritdoc/>
    public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var key = (consumer, messageId);
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.CompletedAt is { } completedAt && now - completedAt < _window)
                    return Task.FromResult(MessageClaim.AlreadyProcessed);
                // A live claim is renewed three times per timeout: its own holder (a second copy with the same envelope
                // id) waits too, until it misses renewals for half the timeout (its release failed).
                var stale = entry.Holder == holder ? _claimTimeout / 2 : _claimTimeout;
                if (entry.CompletedAt is null && now - entry.ClaimedAt < stale)
                    return Task.FromResult(MessageClaim.InProgress);

                // An earlier attempt of the same copy whose release failed, an abandoned claim or an entry older than the window.
                entry.ClaimedAt = now;
                entry.Holder = holder;
                entry.CompletedAt = null;
                return Task.FromResult(MessageClaim.Claimed);
            }

            _entries[key] = new Entry(now, holder);
            _order.Enqueue(key);
            while (_entries.Count > _capacity && _order.TryDequeue(out var oldest))
                _entries.Remove(oldest);
            return Task.FromResult(MessageClaim.Claimed);
        }
    }

    /// <inheritdoc/>
    public Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (Held(consumer, messageId, holder) is { } entry)
                entry.ClaimedAt = _time.GetUtcNow();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    /// <remarks>Always <c>false</c>: the in-memory state cannot take part in a database transaction.</remarks>
    public Task<bool> TryCompleteInTransactionAsync(
        string consumer, Guid messageId, Guid holder, DbTransaction transaction, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <inheritdoc/>
    public Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (Held(consumer, messageId, holder) is { } entry)
                entry.CompletedAt = _time.GetUtcNow();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default)
    {
        lock (_lock)
        {
            // The entry stays (its place in the eviction order too); a claim time long ago lets the next claim take it.
            if (Held(consumer, messageId, holder) is { } entry)
                entry.ClaimedAt = DateTimeOffset.MinValue;
        }

        return Task.CompletedTask;
    }

    private Entry? Held(string consumer, Guid messageId, Guid holder) =>
        _entries.TryGetValue((consumer, messageId), out var entry) && entry.CompletedAt is null && entry.Holder == holder
            ? entry
            : null;
}
