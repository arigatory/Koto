using Bonus.Domain.TopUps;

namespace Bonus.Application.TopUps;

using Koto.Application;

/// <summary>What the client reads by the id: awaiting-partner, credited or refused with a reason.</summary>
public sealed record TopUpDto(Guid TopUpId, Guid AccountId, int Points, string Status, string? RefusalReason, bool ReleasePending)
{
    public static TopUpDto Of(TopUp t) => new(t.Id.Value, t.AccountId.Value, t.Points, t.Status switch
    {
        TopUpStatus.AwaitingHold => "awaiting-partner",
        TopUpStatus.Credited => "credited",
        _ => "refused",
    }, t.RefusalReason, t.ReleasePending);
}

public sealed record GetTopUpQuery(Guid TopUpId) : IQuery<TopUpDto>;

public sealed class GetTopUpHandler(ITopUpRepository topUps) : IQueryHandler<GetTopUpQuery, TopUpDto>
{
    public async Task<AppResult<TopUpDto>> HandleAsync(GetTopUpQuery query, CancellationToken ct = default)
    {
        var topUp = await topUps.GetByIdAsync(new TopUpId(query.TopUpId), ct);
        if (topUp is null) return new TopUpNotFound(query.TopUpId);

        return TopUpDto.Of(topUp);
    }
}

/// <summary>A page of the top-ups that wait for the partner, for the job that settles them.</summary>
public sealed record FindWaitingTopUpsQuery(Guid? After, int Take) : IQuery<IReadOnlyList<WaitingTopUp>>;

public sealed class FindWaitingTopUpsHandler(ITopUpRepository topUps) : IQueryHandler<FindWaitingTopUpsQuery, IReadOnlyList<WaitingTopUp>>
{
    public async Task<AppResult<IReadOnlyList<WaitingTopUp>>> HandleAsync(FindWaitingTopUpsQuery query, CancellationToken ct = default) =>
        AppResult<IReadOnlyList<WaitingTopUp>>.Success(await topUps.WaitingAsync(query.After, query.Take, ct));
}

/// <summary>How many top-ups have waited for the partner past the deadline, whatever their state: a person must know.</summary>
public sealed record CountOverdueTopUpsQuery : IQuery<int>;

public sealed class CountOverdueTopUpsHandler(ITopUpRepository topUps, TimeProvider clock) : IQueryHandler<CountOverdueTopUpsQuery, int>
{
    public async Task<AppResult<int>> HandleAsync(CountOverdueTopUpsQuery query, CancellationToken ct = default) =>
        await topUps.CountWaitingSinceAsync(clock.GetUtcNow() - TopUp.PartnerDeadline, ct);
}
