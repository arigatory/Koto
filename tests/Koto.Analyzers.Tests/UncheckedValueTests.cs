using AwesomeAssertions;
using Microsoft.CodeAnalysis;

namespace Koto.Analyzers.Tests;

/// <summary>KOTO005 — <c>.Value</c> of a result read without first checking that it succeeded.</summary>
public class UncheckedValueTests
{
    [Fact]
    public async Task Value_read_without_a_check_is_reported()
    {
        var found = await Analyzed.Members("""
            public int Handle(Order order)
            {
                var counted = order.Count();
                return counted.Value;
            }
            """);

        var diagnostic = found.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("KOTO005");
        diagnostic.Code.Should().Be("counted.Value");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Message.Should().Be(
            "'counted.Value' is read without checking that 'counted' succeeded, so a refusal would throw here. " +
            "Check it first: 'if (counted.IsFailure) return counted.Errors;'.");
    }

    [Fact]
    public async Task Value_of_a_call_is_reported()
    {
        var found = await Analyzed.Members("""
            public static readonly int Ten = new Order().Count().Value;
            """);

        found.Should().ContainSingle().Which.Code.Should().Be("new Order().Count().Value");
    }

    [Fact]
    public async Task Value_of_an_application_result_is_checked_too()
    {
        var found = await Analyzed.Members("""
            public async Task<int> Handle(IOrders orders)
            {
                var counted = await orders.CountAsync();
                return counted.Value;
            }
            """);

        found.Should().ContainSingle().Which.Id.Should().Be("KOTO005");
    }

    [Fact]
    public async Task A_guard_that_leaves_the_method_makes_the_value_safe()
    {
        var found = await Analyzed.Members("""
            public Result<int> Returns(Order order)
            {
                var counted = order.Count();
                if (counted.IsFailure) return counted.Errors;
                return counted.Value + 1;
            }

            public int Throws(Order order)
            {
                var counted = order.Count();
                if (!counted.IsSuccess)
                {
                    throw new InvalidOperationException("No count.");
                }

                return counted.Value;
            }

            public int InALoop(List<Order> orders)
            {
                var total = 0;
                foreach (var order in orders)
                {
                    var counted = order.Count();
                    if (counted.IsFailure) continue;
                    total += counted.Value;
                }

                return total;
            }

            public Result<int> Both(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                if (first.IsFailure || second.IsFailure) return Result.Combine(first, second).Errors;
                return first.Value + second.Value;
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_branch_that_knows_the_result_succeeded_is_safe()
    {
        var found = await Analyzed.Members("""
            public int Inside(Order order)
            {
                var counted = order.Count();
                if (counted.IsSuccess)
                {
                    return counted.Value;
                }

                return 0;
            }

            public int Else(Order order)
            {
                var counted = order.Count();
                if (counted.IsFailure) return 0;
                else return counted.Value;
            }

            public int Ternary(Order order)
            {
                var counted = order.Count();
                return counted.IsSuccess ? counted.Value : 0;
            }

            public bool Condition(Order order)
            {
                var counted = order.Count();
                return counted.IsSuccess && counted.Value > 0 || counted.IsFailure;
            }

            public bool Negated(Order order)
            {
                var counted = order.Count();
                return counted.IsFailure || counted.Value > 0;
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_check_of_another_result_does_not_count()
    {
        var found = await Analyzed.Members("""
            public int Handle(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                if (first.IsFailure) return 0;
                return second.Value;
            }

            public int AfterTheBranch(Order order)
            {
                var counted = order.Count();
                if (counted.IsSuccess) { }
                return counted.Value;
            }
            """);

        found.Select(f => f.Code).Should().Equal("second.Value", "counted.Value");
    }

    [Fact]
    public async Task Tests_may_read_the_value_they_expect()
    {
        var found = await Analyzed.TestMembers("""
            public int Arrange(Order order) => order.Count().Value;
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_value_property_of_something_else_is_not_a_result()
    {
        var found = await Analyzed.Members("""
            public int Nullable(int? number) => number.HasValue ? number.Value : 0;

            public string Pair(KeyValuePair<int, string> pair) => pair.Value;
            """);

        found.Should().BeEmpty();
    }
}
