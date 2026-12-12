using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
    Task<Result> CreditAsync(Guid withdrawalId, Guid accountId, int points, Reward reward, CancellationToken ct);

    /// <summary>Cancels what the key credited and forbids a later credit under it, also when the key is new to the partner.</summary>
    Task<Result> CancelCreditAsync(Guid withdrawalId, CancellationToken ct);

    /// <summary>Sets the member's points aside: the member cannot spend them there, and has nothing here yet.</summary>
    Task<Result> HoldAsync(Guid topUpId, Guid accountId, int points, CancellationToken ct);

    /// <summary>Releases what the key holds and forbids a later hold under it, also when the key is new to the partner.</summary>
    Task<Result> ReleaseHoldAsync(Guid topUpId, CancellationToken ct);
}

/// <summary>A 2xx that does not say what the partner applied: a page of a proxy, another shape, another key. Unknown, like a timeout.</summary>
public sealed record PartnerAnswerNotUnderstood() : Error("bonus.partner.answer-not-understood", "The partner's answer does not name the key it applied.");

public sealed class PartnerClient(HttpClient http) : ServiceHttpClient(http), IPartnerProgramme
{
    public Task<Result> CreditAsync(Guid withdrawalId, Guid accountId, int points, Reward reward, CancellationToken ct) =>
        ApplyAsync("/credits", WithdrawalKey(withdrawalId), new { member = accountId, points, reward = reward == Reward.Miles ? "miles" : "gift-card" }, ct);

    public Task<Result> CancelCreditAsync(Guid withdrawalId, CancellationToken ct) =>
        ApplyAsync("/credits/cancel", WithdrawalKey(withdrawalId), null, ct);

    public Task<Result> HoldAsync(Guid topUpId, Guid accountId, int points, CancellationToken ct) =>
        ApplyAsync("/holds", TopUpKey(topUpId), new { member = accountId, points }, ct);

    public Task<Result> ReleaseHoldAsync(Guid topUpId, CancellationToken ct) =>
        ApplyAsync("/holds/release", TopUpKey(topUpId), null, ct);

    public static string WithdrawalKey(Guid withdrawalId) => $"withdrawal-{withdrawalId}";

    public static string TopUpKey(Guid topUpId) => $"top-up-{topUpId}";

    #region snippet:saga-partner-client
    // The key makes the call safe to repeat: the client's own retries, the message's and the job's all send the same one.
    private async Task<Result> ApplyAsync(string path, string key, object? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) }
            .WithIdempotencyKey(key);

        Result<Applied> answer;
        try
        {
            answer = await ReadResultAsync<Applied>(SendAsync(request, ct), ct);
        }
        catch (JsonException)
        {
            return new PartnerAnswerNotUnderstood();   // a 2xx that is not the partner's JSON
        }

        if (answer.IsFailure) return answer.Errors;

        // A success counts only when it names the key the partner applied.
        return answer.Value.Key == key ? Result.Ok : new PartnerAnswerNotUnderstood();
    }

    // A refusal is a 4xx with the partner's code. On 429 and 5xx the body is not read, whatever it says: the call may
    // have been applied, so the answer is read by its status alone — unknown.
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await Http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) response.Content = null;
        return response;
    }

    private sealed record Applied(string? Key);
    #endregion
}
