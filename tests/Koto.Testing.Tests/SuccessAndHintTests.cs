using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Assertions;
using PureDomain.Accounts;
using PureDomain.Orders;

namespace Koto.Testing.Tests;

/// <summary><c>BeSuccess().Which</c> mirrors <c>BeFailureWith&lt;T&gt;().Which</c>; a near miss points at <c>HaveError&lt;T&gt;</c>.</summary>
public class SuccessAndHintTests
{
    [Fact]
    public void BeSuccess_gives_the_value_of_a_domain_result()
    {
        Result<int> counted = 42;

        counted.Should().BeSuccess().Which.Should().Be(42);
    }

    [Fact]
    public void BeSuccess_gives_the_value_of_an_application_result()
    {
        AppResult<string> answered = "ok";

        answered.Should().BeSuccess().Which.Should().Be("ok");
    }

    [Fact]
    public void BeSuccess_still_chains_with_And()
    {
        Result<int> counted = 42;

        counted.Should().BeSuccess().And.HaveValue(42);
    }

    [Fact]
    public void BeFailureWith_points_at_HaveError_when_the_rule_is_there_but_not_first()
    {
        var result = Result.Failure(new Error[] { new OrderAlreadyCancelled(new OrderId(Guid.Empty)), new InsufficientFunds(10, 15) });

        var act = () => result.Should().BeFailureWith<InsufficientFunds>();

        act.Should().Throw<Exception>()
            .WithMessage("*first error is OrderAlreadyCancelled*")
            .WithMessage("*InsufficientFunds is among the other errors*HaveError<InsufficientFunds>()*");
    }

    [Fact]
    public void BeFailureWith_does_not_mention_HaveError_when_the_rule_is_not_there_at_all()
    {
        Result result = new OrderAlreadyCancelled(new OrderId(Guid.Empty));

        var act = () => result.Should().BeFailureWith<InsufficientFunds>();

        act.Should().Throw<Exception>().Which.Message.Should().NotContain("HaveError");
    }
}
