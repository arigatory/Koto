using AwesomeAssertions;
using Microsoft.CodeAnalysis;

namespace Koto.Analyzers.Tests;

/// <summary>KOTO002 — returning <c>FirstError</c> as the failure loses every other error.</summary>
public class FirstErrorReturnedTests
{
    [Fact]
    public async Task Returning_FirstError_from_a_domain_operation_is_reported()
    {
        var found = await Analyzed.Members("""
            public Result Handle(Order order)
            {
                var counted = order.Count();
                if (counted.IsFailure) return counted.FirstError;
                return Result.Ok;
            }
            """);

        var diagnostic = found.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("KOTO002");
        diagnostic.Code.Should().Be("counted.FirstError");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Message.Should().Be(
            "'counted.FirstError' passes on only the first error and loses the others. Return 'counted.Errors' instead.");
    }

    [Fact]
    public async Task Returning_FirstError_from_a_handler_is_reported()
    {
        var found = await Analyzed.Members("""
            public async Task<AppResult<int>> Handle(IOrders orders, Order order)
            {
                var cancelled = await orders.CancelAsync(order);
                if (cancelled.IsFailure) return cancelled.FirstError;

                var counted = order.Count();
                if (counted.IsFailure) return counted.FirstError;
                return counted.Value;
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO002", "cancelled.FirstError"),
            ("KOTO002", "counted.FirstError"));
    }

    [Fact]
    public async Task Binding_FirstError_to_a_field_still_loses_the_others()
    {
        var found = await Analyzed.Members("""
            public AppResult Handle(Order order)
            {
                var counted = order.Count();
                if (counted.IsFailure) return counted.FirstError.ForField("count");
                return AppResult.Ok;
            }
            """);

        var diagnostic = found.Should().ContainSingle().Subject;
        diagnostic.Code.Should().Be("counted.FirstError");
        diagnostic.Message.Should().EndWith("Return 'counted.Errors' instead.");
    }

    [Fact]
    public async Task Expression_bodies_and_lambdas_are_covered()
    {
        var found = await Analyzed.Members("""
            public Result Short(Order order) => order.Count().FirstError;

            public Func<Result<int>, Result> Lambda() => counted => counted.FirstError;
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO002", "order.Count().FirstError"),
            ("KOTO002", "counted.FirstError"));
        found[0].Message.Should().EndWith("Return 'order.Count().Errors' instead.");
    }

    [Fact]
    public async Task Reading_FirstError_is_fine_when_it_is_not_the_answer()
    {
        var found = await Analyzed.Members("""
            public Error Headline(Result<int> counted) => counted.FirstError;

            public string Code(Result<int> counted)
            {
                var first = counted.FirstError;
                return first.Code;
            }

            public Result PassedOnWhole(Result<int> counted)
            {
                if (counted.IsFailure) return counted.Errors;
                return Result.Ok;
            }

            public Result ADifferentError(Result<int> counted)
            {
                if (counted.IsFailure) return new Refused();
                return Result.Ok;
            }
            """);

        found.Should().BeEmpty();
    }
}
