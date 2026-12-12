using Bonus.Domain.TopUps;
using Koto.Application;
using Koto.Domain;

namespace Bonus.Application.TopUps;

public interface ITopUpRepository : IRepository<TopUp, TopUpId>
{
    /// <summary>
    /// A page of the top-ups that wait for the partner (awaiting the hold, or refused with a release pending), in the
    /// order of their ids, after the id <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<WaitingTopUp>> WaitingAsync(Guid? after, int take, CancellationToken ct);

    /// <summary>How many top-ups requested before <paramref name="before"/> still wait for the partner.</summary>
    Task<int> CountWaitingSinceAsync(DateTimeOffset before, CancellationToken ct);
}

/// <summary>A top-up that waits for the partner, as the job reads it.</summary>
public sealed record WaitingTopUp(Guid TopUpId, Guid AccountId, int Points, bool ReleasePending, DateTimeOffset RequestedAt);

public sealed record TopUpNotFound(Guid TopUpId) : Error("bonus.top-up.not-found", "There is no such top-up.");
