using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Assertions;

namespace Koto.Testing.Tests;

/// <summary>Assertions for the results without a value: <see cref="Result"/> and <see cref="AppResult"/>.</summary>
public class ResultWithoutValueAssertionsTests
{
    private static readonly Error NotFound = new TestError("orders.order.not-found", "Not found");
    private static readonly Error Cancelled = new TestError("orders.order.already-cancelled", "Already cancelled");

    [Fact]
    public void Domain_BeSuccess_passes_on_Ok_and_fails_on_a_failure_naming_its_code()
    {
        Result.Ok.Should().BeSuccess();

        var act = () => Result.Failure(NotFound).Should().BeSuccess();

        act.Should().Throw<Exception>().WithMessage("*orders.order.not-found*");
    }

    [Fact]
    public void Domain_BeFailure_fails_on_Ok()
    {
        Result.Failure(NotFound).Should().BeFailure();

        var act = () => Result.Ok.Should().BeFailure();

        act.Should().Throw<Exception>().WithMessage("*but it succeeded*");
    }

    [Fact]
    public void Domain_BeFailureWith_and_HaveErrors_check_codes()
    {
        Result failed = new ErrorList<Error>([NotFound, Cancelled]);

        failed.Should().BeFailureWith("orders.order.not-found")
            .And.HaveErrors("orders.order.not-found", "orders.order.already-cancelled");

        var act = () => failed.Should().BeFailureWith("orders.order.already-cancelled");

        act.Should().Throw<Exception>().WithMessage("*orders.order.not-found*");
    }

    [Fact]
    public void App_BeSuccess_passes_on_Ok_and_fails_on_a_failure_naming_its_code()
    {
        AppResult.Ok.Should().BeSuccess();

        AppResult failed = NotFound;
        var act = () => failed.Should().BeSuccess();

        act.Should().Throw<Exception>().WithMessage("*orders.order.not-found*");
    }

    [Fact]
    public void App_BeFailureWith_HaveErrors_and_HaveErrorForField_work_without_a_value()
    {
        AppResult failed = new ErrorList<EnrichedError>([EnrichedError.From(NotFound), Cancelled.ForField("OrderId")]);

        failed.Should().BeFailureWith("orders.order.not-found")
            .And.HaveErrors("orders.order.not-found", "orders.order.already-cancelled")
            .And.HaveErrorForField("orderId");

        var act = () => failed.Should().HaveErrorForField("email");

        act.Should().Throw<Exception>().WithMessage("*email*");
    }
}
