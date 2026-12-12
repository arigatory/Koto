namespace Shop.Api.Endpoints;

/// <summary>
/// One client guesses at most <see cref="PerMinute"/> promo codes a minute, across all orders: the HTTP boundary's own
/// rule, by the client's address. A guess is taken before the command and counts only when the code was unknown.
/// </summary>
public sealed class PromoCodeGuesses(TimeProvider clock)
{
    public const int PerMinute = 5;

    private readonly Dictionary<string, (DateTimeOffset Since, int Taken)> _clients = [];

    /// <summary>A guess for <paramref name="client"/>, or <c>null</c> when the client has used up the minute.</summary>
    public Guess? Take(string client)
    {
        lock (_clients)
        {
            var now = clock.GetUtcNow();
            var (since, taken) = _clients.GetValueOrDefault(client, (now, 0));
            if (now - since >= TimeSpan.FromMinutes(1)) (since, taken) = (now, 0);
            if (taken >= PerMinute) return null;

            _clients[client] = (since, taken + 1);
            return new Guess(this, client);
        }
    }

    public int TakenBy(string client)
    {
        lock (_clients)
            return _clients.GetValueOrDefault(client).Taken;
    }

    private void GiveBack(string client)
    {
        lock (_clients)
        {
            if (_clients.TryGetValue(client, out var window) && window.Taken > 0)
                _clients[client] = window with { Taken = window.Taken - 1 };
        }
    }

    /// <summary>A guess goes back when it is disposed, unless it was kept.</summary>
    public sealed class Guess(PromoCodeGuesses guesses, string client) : IDisposable
    {
        private bool _kept;
        private bool _done;

        public void Keep() => _kept = true;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            if (!_kept) guesses.GiveBack(client);
        }
    }
}
