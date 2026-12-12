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
    public async Task In_an_expression_tree_the_hint_is_a_method_that_restores_the_value()
    {
        // review4-core Н4-8: an EF Core value converter is an expression tree, where no statement fits.
        var found = await Analyzed.Members("""
            public static Result<int> Parse(string text) => int.Parse(text);
            public System.Linq.Expressions.Expression<Func<string, int>> FromColumn = text => Parse(text).Value;
            """);

        found.Should().ContainSingle().Which.Message.Should().Be(
            "'Parse(text).Value' is read inside an expression tree (an EF Core value converter, a query), where no " +
            "statement fits and a refusal would throw from inside the library. Restore the value in a method that checks " +
            "the result, and call it: 'text => Restore(text)' with 'var result = Parse(text); return result.IsSuccess ? " +
            "result.Value : throw new InvalidOperationException(…);'.");
    }

    [Fact]
    public async Task A_method_that_restores_the_value_from_a_column_passes()
    {
        var found = await Analyzed.Members("""
            public static Result<int> Parse(string text) => int.Parse(text);
            public System.Linq.Expressions.Expression<Func<string, int>> FromColumn = text => Restore(text);

            // The column was valid when it was written; a value it no longer parses to is broken data.
            private static int Restore(string text)
            {
                var parsed = Parse(text);
                return parsed.IsSuccess ? parsed.Value : throw new InvalidOperationException($"'{text}' in the database is no number.");
            }
            """);

        found.Should().BeEmpty();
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

    [Fact]
    public async Task Forms_of_a_check_from_the_third_review_are_understood()
    {
        // review3-core Н-2: A2 else-if after the guard, A3 switch statement, A4 a result held by a record, A5 the check in a bool.
        var found = await Analyzed.Members("""
            public sealed record Parsed(Result<int> Count);

            public Result<int> ElseIf(Order order, bool flag)
            {
                var counted = order.Count();
                if (counted.IsFailure) return counted.Errors;
                else if (flag) Console.WriteLine("flag");
                return counted.Value;
            }

            public Result<int> ElseLeaves(Order order)
            {
                var counted = order.Count();
                if (counted.IsSuccess) Console.WriteLine("ok");
                else return counted.Errors;
                return counted.Value;
            }

            public int SwitchStatement(Result<int> counted)
            {
                switch (counted.IsSuccess)
                {
                    case true: return counted.Value;
                    default: return 0;
                }
            }

            public int SwitchOnPattern(Result<int> counted)
            {
                switch (counted)
                {
                    case { IsFailure: true }: return 0;
                    case { IsSuccess: true }:
                        var value = counted.Value;
                        return value;
                    default: return 0;
                }
            }

            public Result<int> HeldByRecord(Parsed parsed)
            {
                if (parsed.Count.IsFailure) return parsed.Count.Errors;
                return parsed.Count.Value;
            }

            public Result<int> CheckInABool(Order order)
            {
                var counted = order.Count();
                var failed = counted.IsFailure;
                if (failed) return counted.Errors;
                return counted.Value;
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task The_optional_value_of_the_skill_passes()
    {
        // review3-core Н-2: skill domain-as-spec.md, a value that may be absent, read with `?.` after the pattern guard.
        var found = await Analyzed.Members("""
            public Result<int?> Optional(Order? order)
            {
                var counted = order is null ? null : order.Count();
                if (counted is { IsFailure: true }) return counted.Errors;
                int? value = counted?.Value;
                return value;
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_conditional_read_without_a_check_is_still_reported()
    {
        var found = await Analyzed.Members("""
            public int? Optional(Order? order)
            {
                var counted = order?.Count();
                return counted?.Value;
            }
            """);

        found.Should().ContainSingle().Which.Message.Should().StartWith("'counted.Value' is read without checking that 'counted' succeeded");
    }

    [Fact]
    public async Task A_result_written_over_after_its_check_is_reported()
    {
        // review3-core Н-2, A1: guard, then a new result in the same variable, then `.Value`.
        var found = await Analyzed.Members("""
            public sealed record Parsed(Result<int> Count);

            public Result<int> Reassigned(Order a, Order b)
            {
                var counted = a.Count();
                if (counted.IsFailure) return counted.Errors;
                counted = b.Count();
                return counted.Value;
            }

            public Result<int> InABool(Order a, Order b)
            {
                var counted = a.Count();
                var failed = counted.IsFailure;
                counted = b.Count();
                if (failed) return counted.Errors;
                return counted.Value;
            }

            public Result<int> RecordReplaced(Parsed parsed, Order b)
            {
                if (parsed.Count.IsFailure) return parsed.Count.Errors;
                parsed = new Parsed(b.Count());
                return parsed.Count.Value;
            }

            public int InALoop(Order a, List<Order> orders)
            {
                var counted = a.Count();
                if (counted.IsFailure) return 0;
                var total = 0;
                foreach (var order in orders)
                {
                    total += counted.Value;
                    counted = order.Count();
                }

                return total;
            }

            public Result<int> PartOfCombine(Order a, Order b)
            {
                var first = a.Count();
                var second = b.Count();
                var both = Result.Combine(first, second);
                first = b.Count();
                if (both.IsFailure) return both.Errors;
                return first.Value;
            }
            """);

        found.Select(f => f.Code).Should().Equal("counted.Value", "counted.Value", "parsed.Count.Value", "counted.Value", "first.Value");
    }

    [Fact]
    public async Task A_result_checked_again_after_it_is_written_over_is_safe()
    {
        var found = await Analyzed.Members("""
            public Result<int> Again(Order a, Order b)
            {
                var counted = a.Count();
                if (counted.IsFailure) return counted.Errors;
                counted = b.Count();
                if (counted.IsFailure) return counted.Errors;
                return counted.Value;
            }
            """);

        found.Should().BeEmpty();
    }
}
