using System.Net;
using System.Text;
using AwesomeAssertions;
using Koto.Testing.Catalog;
using Koto.Testing.Integration;
using Meetups.Domain;

namespace Koto.Testing.Integration.Tests;

/// <summary>
/// A refusal over HTTP is named by its error type, the way a handler's refusal is (owner's decision 7 of round 4): the
/// envelope's first error has the code of <c>TError</c>, and the coverage check counts the assertion.
/// </summary>
public class RefusalAssertionsTests
{
    private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Refusal(HttpStatusCode status, string code, string details = "{}") => Response(status,
        $$"""{"success":false,"result":null,"errors":[{"code":"{{code}}","message":"No.","field":null,"details":{{details}}}],"correlationId":"c","timestamp":"2026-12-12T00:00:00+00:00"}""");

    [Fact]
    public void A_refusal_whose_first_error_has_the_code_of_the_type_passes_and_gives_the_error()
    {
        using var response = Refusal(HttpStatusCode.UnprocessableEntity, "meetups.capacity.negative", """{"seats":-1}""");

        var error = response.Should().BeRefusalWith<CapacityIsNegative>().Which;

        error.GetProperty("details").GetProperty("seats").GetInt32().Should().Be(-1);
    }

    [Fact]
    public void A_success_is_not_a_refusal()
    {
        using var response = Response(HttpStatusCode.OK, """{"id":1}""");

        var check = () => response.Should().BeRefusalWith<CapacityIsNegative>();

        check.Should().Throw<Exception>().Which.Message.Should()
            .Be("Expected response to be a refusal with CapacityIsNegative (meetups.capacity.negative), but it succeeded with 200.");
    }

    [Fact]
    public void A_refusal_with_another_first_error_names_it()
    {
        using var response = Refusal(HttpStatusCode.BadRequest, "meetups.title.blank");

        var check = () => response.Should().BeRefusalWith<CapacityIsNegative>();

        check.Should().Throw<Exception>().Which.Message.Should()
            .Be("Expected response to be a refusal with CapacityIsNegative (meetups.capacity.negative), but its first error is meetups.title.blank (400).");
    }

    [Fact]
    public void A_failure_without_the_envelope_says_so()
    {
        using var response = Response(HttpStatusCode.InternalServerError, "oops");

        var check = () => response.Should().BeRefusalWith<CapacityIsNegative>();

        check.Should().Throw<Exception>().Which.Message.Should()
            .Be("Expected response to be a refusal with CapacityIsNegative (meetups.capacity.negative), but 500 has no envelope with errors.");
    }

    [Fact]
    public void The_coverage_check_counts_a_refusal_over_HTTP()
    {
        using var response = Refusal(HttpStatusCode.BadRequest, "meetups.title.blank");
        response.Should().BeRefusalWith<TitleIsBlank>();

        var check = () => ErrorCatalog.ShouldBeCovered(typeof(RefusalAssertionsTests).Assembly, typeof(Meetup).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().NotContain("TitleIsBlank");
        message.Should().Contain("MeetupInThePast");
    }
}
