using Microsoft.Extensions.Options;

namespace Koto.Messaging.Wolverine.Consuming;

/// <summary>
/// In-memory <see cref="IProcessedMessageStore"/> for development and tests: the state lives in one process and is
/// lost on restart. Outside the <c>Development</c> environment the host refuses to start with it unless
/// <see cref="KotoWolverineOptions.AllowInMemoryProcessedMessageStore"/> is set. Holds at most
/// <see cref="KotoWolverineOptions.InMemoryStoreCapacity"/> entries, dropping the oldest.
/// </summary>
public sealed class InMemoryProcessedMessageStore : IProcessedMessageStore
{
    private sealed class Entry(DateTimeOffset claimedAt)
    {
        public DateTimeOffset ClaimedAt { get; set; } = claimedAt;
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
    public Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var key = (consumer, messageId);
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.CompletedAt is { } completedAt && now - completedAt < _window)
                    return Task.FromResult(MessageClaim.AlreadyProcessed);
                if (entry.CompletedAt is null && now - entry.ClaimedAt < _claimTimeout)
                    return Task.FromResult(MessageClaim.InProgress);

                // Expired: an abandoned claim or an entry older than the window.
                entry.ClaimedAt = now;
                entry.CompletedAt = null;
                return Task.FromResult(MessageClaim.Claimed);
            }

            _entries[key] = new Entry(now);
            _order.Enqueue(key);
            while (_entries.Count > _capacity && _order.TryDequeue(out var oldest))
                _entries.Remove(oldest);
            return Task.FromResult(MessageClaim.Claimed);
        }
    }

    /// <inheritdoc/>
    public Task CompleteAsync(string consumer, Guid messageId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue((consumer, messageId), out var entry))
                entry.CompletedAt = _time.GetUtcNow();
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task ReleaseAsync(string consumer, Guid messageId, CancellationToken ct = default)
    {
        lock (_lock)
        {
            // The entry stays (its place in the eviction order too); a claim time long ago lets the next claim take it.
            if (_entries.TryGetValue((consumer, messageId), out var entry) && entry.CompletedAt is null)
                entry.ClaimedAt = DateTimeOffset.MinValue;
        }

        return Task.CompletedTask;
    }
}
