using System.Net.Http.Json;
using Bonus.Domain.Withdrawals;
using Koto.Domain;
using Koto.Infrastructure.Http;

namespace Bonus.Worker.Partner;

/// <summary>
/// The partner's loyalty programme. Every call carries the id of the withdrawal or of the top-up as its key: the
/// partner applies a key once and answers a repeat the same way.
/// </summary>
public interface IPartnerProgramme
{
    /// <summary>Credits the points to the member: miles or a gift card.</summary>
    Task<Result<PartnerCredit>> CreditAsync(Guid withdrawalId, Guid accountId, int points, Reward reward, CancellationToken ct);

    /// <summary>Cancels what the key credited and forbids a later credit under it, also when the key is new to the partner.</summary>
    Task<Result> CancelCreditAsync(Guid withdrawalId, CancellationToken ct);

    /// <summary>Sets the member's points aside: the member cannot spend them there, and has nothing here yet.</summary>
    Task<Result<PartnerHold>> HoldAsync(Guid topUpId, Guid accountId, int points, CancellationToken ct);

    /// <summary>Releases what the key holds and forbids a later hold under it, also when the key is new to the partner.</summary>
    Task<Result> ReleaseHoldAsync(Guid topUpId, CancellationToken ct);
}

public sealed record PartnerCredit(Guid CreditId);

public sealed record PartnerHold(Guid HoldId);

public sealed class PartnerClient(HttpClient http) : ServiceHttpClient(http), IPartnerProgramme
{
    public Task<Result<PartnerCredit>> CreditAsync(Guid withdrawalId, Guid accountId, int points, Reward reward, CancellationToken ct) =>
        ReadResultAsync<PartnerCredit>(Http.SendAsync(Post("/credits", WithdrawalKey(withdrawalId),
            new { member = accountId, points, reward = reward == Reward.Miles ? "miles" : "gift-card" }), ct), ct);

    public Task<Result> CancelCreditAsync(Guid withdrawalId, CancellationToken ct) =>
        ReadResultAsync(Http.SendAsync(Post("/credits/cancel", WithdrawalKey(withdrawalId)), ct), ct);

    public Task<Result<PartnerHold>> HoldAsync(Guid topUpId, Guid accountId, int points, CancellationToken ct) =>
        ReadResultAsync<PartnerHold>(Http.SendAsync(Post("/holds", TopUpKey(topUpId), new { member = accountId, points }), ct), ct);

    public Task<Result> ReleaseHoldAsync(Guid topUpId, CancellationToken ct) =>
        ReadResultAsync(Http.SendAsync(Post("/holds/release", TopUpKey(topUpId)), ct), ct);

    public static string WithdrawalKey(Guid withdrawalId) => $"withdrawal-{withdrawalId}";

    public static string TopUpKey(Guid topUpId) => $"top-up-{topUpId}";

    // The key makes the call safe to repeat: the client's own retries, the message's and the job's all send the same one.
    private static HttpRequestMessage Post(string path, string key, object? body = null) =>
        new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) }
            .WithIdempotencyKey(key);
}
