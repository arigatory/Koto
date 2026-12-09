using AwesomeAssertions;
using Koto.Api.AspNetCore;
using Koto.Domain;

namespace Koto.Infrastructure.Http.Tests;

/// <summary>A remote outage reaches the caller's API as a dependency problem (5xx/429), never as the caller's 400.</summary>
public sealed class StatusClassTests
{
    public static TheoryData<Error, int> Remote => new()
    {
        { new HttpErrors.UpstreamUnavailable(503), 503 },
        { new HttpErrors.UpstreamUnavailable(null), 503 },
        { new HttpErrors.UpstreamTimeout(null), 504 },
        { new HttpErrors.UpstreamFailed(500), 502 },
        { new HttpErrors.RateLimited(5), 429 },
        { new HttpErrors.ResourceNotFound(), 404 },
        { new HttpErrors.ResourceConflict(), 409 },
        { new HttpErrors.RequestInvalid("bad"), 400 },
    };

    [Theory]
    [MemberData(nameof(Remote))]
    public void Http_errors_map_to_their_status_class(Error error, int status) =>
        new KotoApiOptions().StatusCodeFor(error).Should().Be(status);
}
