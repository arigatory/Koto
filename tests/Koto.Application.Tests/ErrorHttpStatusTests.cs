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
        ErrorHttpStatus.Of(code, boundToField: false).Should().Be(status);

    [Theory]
    [InlineData("shop.email.malformed", 400)]
    [InlineData("shop.email.already-registered", 409)]
    [InlineData("shop.order.rate-limited", 429)]
    public void A_field_makes_a_rule_violation_a_bad_request_but_keeps_the_classes_above_it(string code, int status) =>
        ErrorHttpStatus.Of(code, boundToField: true).Should().Be(status);

    [Fact]
    public void The_fallback_is_the_callers_choice() =>
        ErrorHttpStatus.Of("shop.order.too-many-lines", boundToField: false, fallback: 409).Should().Be(409);
}
