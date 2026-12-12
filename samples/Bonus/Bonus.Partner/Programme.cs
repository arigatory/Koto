namespace Bonus.Partner;

/// <summary>
/// The partner's loyalty programme, faked: what a member can spend there, and what every key holds. It applies a key
/// once and answers a repeat the same way; a cancellation or a release forbids its key for good, also a key it has not
/// seen yet. A success names the key it applied; a refusal is an envelope with a code of the partner's own, kept under
/// the key.
/// </summary>
public sealed class Programme
{
    public const string MemberNotEnrolled = "partner.member.not-enrolled";
    public const string NotEnoughPoints = "partner.member.not-enough-points";
    public const string CreditCancelled = "partner.credit.cancelled";
    public const string CreditAlreadySpent = "partner.credit.already-spent";
    public const string CreditCannotBeCancelled = "partner.credit.cannot-be-cancelled";
    public const string HoldReleased = "partner.hold.released";

    private static readonly Answer Unavailable = new(503, null);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _spendable = [];
    private readonly Dictionary<string, Entry> _credits = [];
    private readonly Dictionary<string, Entry> _holds = [];
    private int _requests;

    // ── Faults: a scenario sets them; the process takes them from POST /faults ──

    /// <summary>The share of calls answered 503 with nothing done. 1: every call.</summary>
    public double FailBefore { get; set; }

    /// <summary>The share of calls that are done and answered 503: the answer is lost. 1: every call.</summary>
    public double LoseAnswer { get; set; }

    /// <summary>Down: the connection is dropped and nothing is done (the process only; see Program.cs).</summary>
    public bool Down { get; set; }

    /// <summary>The members spend their miles at once: a cancellation of a credit comes too late and is rejected.</summary>
    public bool MembersSpendAtOnce { get; set; }

    // ── The contract ──

    public void Enroll(Guid member, int points)
    {
        lock (_gate) _spendable[member] = points;
    }

    public Answer Credit(string key, Guid member, int points, string reward) => Call(() =>
    {
        if (_credits.TryGetValue(key, out var seen)) return seen.Answer;
        if (!_spendable.ContainsKey(member)) return Keep(_credits, key, new Entry("refused", member, 0, reward, Refusal(422, MemberNotEnrolled)));

        _spendable[member] += points;
        return Keep(_credits, key, new Entry("credited", member, points, reward, Applied(key)));
    });

    public Answer CancelCredit(string key) => Call(() =>
    {
        // Nothing is credited under the key, perhaps not yet: the cancellation succeeds and forbids a later credit.
        if (!_credits.TryGetValue(key, out var seen) || seen.Status != "credited")
            return Forbid(_credits, key, "cancelled", Refusal(409, CreditCancelled));

        if (seen.Reward != "miles") return Refusal(422, CreditCannotBeCancelled);
        if (MembersSpendAtOnce || seen.Spent)
        {
            seen.Spent = true;   // spent stays spent: a repeat is rejected the same way
            return Refusal(422, CreditAlreadySpent);
        }

        _spendable[seen.Member] -= seen.Points;
        return Forbid(_credits, key, "cancelled", Refusal(409, CreditCancelled));
    });

    public Answer Hold(string key, Guid member, int points) => Call(() =>
    {
        if (_holds.TryGetValue(key, out var seen)) return seen.Answer;
        if (!_spendable.TryGetValue(member, out var spendable)) return Keep(_holds, key, new Entry("refused", member, 0, "", Refusal(422, MemberNotEnrolled)));
        if (spendable < points) return Keep(_holds, key, new Entry("refused", member, 0, "", Refusal(422, NotEnoughPoints)));

        _spendable[member] -= points;
        return Keep(_holds, key, new Entry("held", member, points, "", Applied(key)));
    });

    public Answer ReleaseHold(string key) => Call(() =>
    {
        // Nothing is held under the key, perhaps not yet: the release succeeds and forbids a later hold.
        if (_holds.TryGetValue(key, out var seen) && seen.Status == "held") _spendable[seen.Member] += seen.Points;
        return Forbid(_holds, key, "released", Refusal(409, HoldReleased));
    });

    /// <summary>What the members can spend, and what every key holds: for the check of a scenario.</summary>
    public State Read()
    {
        lock (_gate)
            return new State(_spendable.Values.Sum(), _requests,
                _credits.ToDictionary(c => c.Key, c => c.Value.Status), _holds.ToDictionary(h => h.Key, h => h.Value.Status));
    }

    // Every call: nothing done and 503, or done — and then the answer may be lost.
    private Answer Call(Func<Answer> work)
    {
        lock (_gate)
        {
            _requests++;
            if (Random.Shared.NextDouble() < FailBefore) return Unavailable;

            var answer = work();
            return Random.Shared.NextDouble() < LoseAnswer ? Unavailable : answer;
        }
    }

    private static Answer Keep(Dictionary<string, Entry> entries, string key, Entry entry)
    {
        entries[key] = entry;
        return entry.Answer;
    }

    // The cancellation or the release itself succeeds, every time; the call it forbids gets the refusal.
    private static Answer Forbid(Dictionary<string, Entry> entries, string key, string status, Answer laterCalls)
    {
        entries[key] = new Entry(status, Guid.Empty, 0, "", laterCalls);
        return Applied(key);
    }

    // A success names the key it applied: the caller can tell the partner's answer from a page of a proxy.
    private static Answer Applied(string key) => new(200, new { key });

    // A refusal the way a Koto service writes it: an envelope with the partner's own code.
    private static Answer Refusal(int status, string code) => new(status, new
    {
        success = false,
        result = (object?)null,
        errors = new[] { new { code, message = code, field = (string?)null, details = new Dictionary<string, object?>() } },
        correlationId = Guid.NewGuid().ToString("N"),
        timestamp = DateTimeOffset.UtcNow,
    });

    private sealed class Entry(string status, Guid member, int points, string reward, Answer answer)
    {
        public string Status { get; } = status;
        public Guid Member { get; } = member;
        public int Points { get; } = points;
        public string Reward { get; } = reward;
        public Answer Answer { get; } = answer;
        public bool Spent { get; set; }
    }
}

public sealed record Answer(int Status, object? Body);

public sealed record State(int Spendable, int Requests, IReadOnlyDictionary<string, string> Credits, IReadOnlyDictionary<string, string> Holds);
