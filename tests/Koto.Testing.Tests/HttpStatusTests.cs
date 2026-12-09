using AwesomeAssertions;
using Koto.Api.AspNetCore;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Inspection;

namespace Koto.Testing.Tests;

/// <summary>The map shows the status the API really answers: Koto.Testing repeats KotoApiOptions' default rules.</summary>
public class HttpStatusTests
{
    private sealed record Coded(string Code) : Error(Code, "x");

    [Theory]
    [InlineData("shop.order.not-found")]
    [InlineData("shop.order.already-cancelled")]
    [InlineData("shop.order.conflict")]
    [InlineData("shop.user.unauthorized")]
    [InlineData("shop.user.forbidden")]
    [InlineData("general.value.is-required")]
    [InlineData("validation.rule.failed")]
    [InlineData("shop.order.too-many-lines")]
    [InlineData("shop.order.missing")]
    public void The_map_and_the_API_agree(string code)
    {
        var options = new KotoApiOptions();
        var error = new Coded(code);

        HttpStatus.Of(code, boundToField: false).Should().Be(options.StatusCodeFor(error));
        HttpStatus.Of(code, boundToField: true).Should().Be(options.StatusCodeFor(error.ForField("field")));
    }
}
