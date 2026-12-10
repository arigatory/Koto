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
            public Result<int> Handle(Order order)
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
    public async Task A_guard_on_the_combined_result_makes_its_parts_safe()
    {
        // rereview-core Н3, T2/T3: Combine succeeds only when every part does.
        var found = await Analyzed.Members("""
            public Result<int> Typed(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                var both = Result.Combine(first, second);
                if (both.IsFailure) return both.Errors;
                return first.Value + second.Value;
            }

            public Result<int> Many(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                var all = Result.Combine(first, second, a.Cancel());
                if (all.IsFailure) return all.Errors;
                return first.Value + second.Value;
            }

            public Result<int> Inline(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                if (Result.Combine(first, second).IsFailure) return Result.Combine(first, second).Errors;
                return first.Value + second.Value;
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_combined_result_that_is_written_over_or_leaves_a_part_out_proves_nothing()
    {
        var found = await Analyzed.Members("""
            public Result<int> Reassigned(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                var all = Result.Combine(first, second, a.Cancel());
                all = b.Cancel();
                if (all.IsFailure) return all.Errors;
                return first.Value;
            }

            public Result<int> LeftOut(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                var some = Result.Combine(first);
                if (some.IsFailure) return some.Errors;
                return second.Value;
            }
            """);

        found.Select(f => f.Code).Should().Equal("first.Value", "second.Value");
    }

    [Fact]
    public async Task A_pattern_that_checks_the_result_counts()
    {
        // T4 and the pattern that reads the value in one go.
        var found = await Analyzed.Members("""
            public Result<int> Property(Order order)
            {
                var counted = order.Count();
                if (counted is { IsFailure: true }) return counted.Errors;
                return counted.Value;
            }

            public Result<int> Negated(Order order)
            {
                var counted = order.Count();
                if (counted is not { IsSuccess: true }) return counted.Errors;
                return counted.Value;
            }

            public Result<int> InOneGo(Order order)
            {
                if (order.Count() is not { IsSuccess: true, Value: var count }) return 0;
                return count;
            }

            public int Inside(Order order) =>
                order.Count() is { IsSuccess: true, Value: > 0 } ? 1 : 0;
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pattern_that_reads_the_value_before_the_check_is_reported()
    {
        var found = await Analyzed.Members("""
            public int Backwards(Order order) =>
                order.Count() is { Value: > 0, IsSuccess: true } ? 1 : 0;
            """);

        found.Should().ContainSingle().Which.Id.Should().Be("KOTO005");
    }

    [Fact]
    public async Task A_switch_on_the_outcome_knows_which_arm_succeeded()
    {
        // T6.
        var found = await Analyzed.Members("""
            public int OnSuccess(Order order)
            {
                var counted = order.Count();
                return counted.IsSuccess switch { true => counted.Value, false => 0 };
            }

            public int OnFailure(Order order)
            {
                var counted = order.Count();
                return counted.IsFailure switch { false => counted.Value, _ => 0 };
            }

            public int OnPattern(Order order)
            {
                var counted = order.Count();
                return counted switch { { IsSuccess: true } => counted.Value, _ => 0 };
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task The_wrong_arm_of_a_switch_is_reported()
    {
        var found = await Analyzed.Members("""
            public int Wrong(Order order)
            {
                var counted = order.Count();
                return counted.IsSuccess switch { false => counted.Value, true => 0 };
            }
            """);

        found.Should().ContainSingle().Which.Code.Should().Be("counted.Value");
    }

    [Fact]
    public async Task A_filter_on_success_makes_the_values_after_it_safe()
    {
        // T5.
        var found = await Analyzed.Members("""
            public IEnumerable<int> Counted(IEnumerable<Order> orders) =>
                orders.Select(order => order.Count()).Where(result => result.IsSuccess).Select(result => result.Value);

            public int First(IEnumerable<Order> orders) =>
                orders.Select(order => order.Count()).Where(result => !result.IsFailure).OrderBy(result => 1).First().Value;
            """);

        found.Select(f => f.Code).Should().Equal("orders.Select(order => order.Count()).Where(result => !result.IsFailure).OrderBy(result => 1).First().Value");
    }

    [Fact]
    public async Task A_filter_on_failure_is_no_proof()
    {
        var found = await Analyzed.Members("""
            public IEnumerable<int> Refused(IEnumerable<Order> orders) =>
                orders.Select(order => order.Count()).Where(result => result.IsFailure).Select(result => result.Value);
            """);

        found.Should().ContainSingle().Which.Code.Should().Be("result.Value");
    }

    [Fact]
    public async Task A_value_read_off_an_expression_is_told_to_keep_the_result_first()
    {
        // reprobe-a Н2: the hint must not repeat the expression — that would send the command twice.
        var found = await Analyzed.Members("""
            public async Task<int> Handle(IOrders orders) => (await orders.CountAsync()).Value;
            """);

        found.Should().ContainSingle().Which.Message.Should().Be(
            "'(await orders.CountAsync()).Value' is read straight off an expression, so a refusal would throw here. " +
            "Keep the result in a variable and check it first: 'var result = await orders.CountAsync(); " +
            "if (result.IsFailure) …', then read 'result.Value'.");
    }

    [Fact]
    public async Task Outside_a_method_that_answers_a_result_the_hint_does_not_return_errors()
    {
        var found = await Analyzed.Members("""
            public int Handle(Order order)
            {
                var counted = order.Count();
                return counted.Value;
            }
            """);

        found.Should().ContainSingle().Which.Message.Should().Be(
            "'counted.Value' is read without checking that 'counted' succeeded, so a refusal would throw here. " +
            "Check it first: 'if (counted.IsFailure) …' (handle the refusal and leave), or read it in 'if (counted.IsSuccess)'.");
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
