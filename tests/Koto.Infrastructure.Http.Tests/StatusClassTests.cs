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
        { new HttpErrors.UpstreamFailed(400), 502 },
        { new HttpErrors.ResponseEmpty(), 502 },
        { new RemoteFailure(RemoteError.UnknownRemoteCode, "Row is invalid."), 502 },
    };

    [Theory]
    [MemberData(nameof(Remote))]
    public void Http_errors_map_to_their_status_class(Error error, int status) =>
        new KotoApiOptions().StatusCodeFor(error).Should().Be(status);

    // Owner decision C10: what ServiceHttpClient makes up by itself tells about the remote service, never about the
    // request of the caller's client: none of its codes is 400 (not understood) or 422 (a rule refused). The errors are
    // found by reflection, so a new one cannot be forgotten.
    [Fact]
    public void No_code_the_client_makes_up_says_the_callers_request_was_wrong()
    {
        var codes = typeof(HttpErrors).Assembly.GetExportedTypes()
            .Where(type => typeof(Error).IsAssignableFrom(type) && !type.IsAbstract && type != typeof(RemoteFailure)
                && !typeof(Koto.Application.EnrichedError).IsAssignableFrom(type))
            .Select(type =>
            {
                var constructor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
                var arguments = constructor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null);
                return ((Error)constructor.Invoke([.. arguments])).Code;
            })
            .Append(RemoteError.UnknownRemoteCode)
            .ToArray();

        codes.Should().Contain(["general.response.empty", "general.remote.upstream-failed", "general.remote.unknown-error"]);
        codes.Should().AllSatisfy(code => new KotoApiOptions().StatusCodeFor(new RemoteFailure(code, "x"))
            .Should().NotBe(400, code).And.NotBe(422, code));
    }
}
