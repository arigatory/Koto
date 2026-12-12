using System.Net.Http.Json;
using Koto.Domain;
using Koto.Infrastructure.Http;

namespace Bonus.Worker.Partner;

/// <summary>The partner's loyalty programme: credits points once per key, cancels what a key holds.</summary>
public interface IPartnerProgramme
{
    Task<Result<PartnerCredit>> CreditAsync(Guid withdrawalId, Guid accountId, int points, CancellationToken ct);
    Task<Result> CancelAsync(Guid withdrawalId, CancellationToken ct);
}

public sealed record PartnerCredit(Guid CreditId);

public sealed class PartnerClient(HttpClient http) : ServiceHttpClient(http), IPartnerProgramme
{
    public Task<Result<PartnerCredit>> CreditAsync(Guid withdrawalId, Guid accountId, int points, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/credits")
        {
            Content = JsonContent.Create(new { accountId, points }),
        }.WithIdempotencyKey($"withdrawal-{withdrawalId}");
        return ReadResultAsync<PartnerCredit>(Http.SendAsync(request, ct), ct);
    }

    public Task<Result> CancelAsync(Guid withdrawalId, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/credits/cancel")
            .WithIdempotencyKey($"withdrawal-{withdrawalId}");
        return ReadResultAsync(Http.SendAsync(request, ct), ct);
    }
}
