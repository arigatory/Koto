using AwesomeAssertions;
using Koto.Application;

namespace Koto.Application.Tests;

/// <summary>
/// The one classifier of HTTP statuses (rereview-core Н4): the API and the domain map both ask it, so the map cannot
/// show a status the API does not answer.
/// </summary>
public class ErrorHttpStatusTests
{
    [Theory]
    [InlineData("shop.order.not-found", 404)]
    [InlineData("shop.order.already-cancelled", 409)]
    [InlineData("general.aggregate.conflict", 409)]
    [InlineData("shop.user.unauthorized", 401)]
    [InlineData("shop.user.forbidden", 403)]
    [InlineData("shop.order.rate-limited", 429)]
    [InlineData("shop.payment.upstream-unavailable", 503)]
    [InlineData("general.remote.upstream-unavailable", 503)]
    [InlineData("shop.payment.upstream-timeout", 504)]
    [InlineData("shop.payment.upstream-failed", 502)]
    [InlineData("general.value.is-required", 400)]
    [InlineData("validation.not-empty.failed", 400)]
    [InlineData("shop.order.too-many-lines", 422)]
    public void A_code_answers_its_class(string code, int status) =>
        ErrorHttpStatus.Of(code).Should().Be(status);

    // Owner decision 2026-12-11 (ADR-026 §3.5 revised): only the code decides. 400 means "the request was not
    // understood" (general.*, validation.*); a refusal of the domain — a value object's included — is 422.
    [Theory]
    [InlineData("shop.email.malformed", 422)]
    [InlineData("shop.customer.staff-address", 422)]
    [InlineData("general.value.is-required", 400)]
    public void A_refusal_of_the_domain_is_422_and_a_request_not_understood_is_400(string code, int status) =>
        ErrorHttpStatus.Of(code).Should().Be(status);

    [Fact]
    public void The_fallback_is_the_callers_choice() =>
        ErrorHttpStatus.Of("shop.order.too-many-lines", fallback: 409).Should().Be(409);
}
