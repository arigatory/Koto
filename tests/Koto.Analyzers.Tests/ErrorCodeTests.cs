using AwesomeAssertions;
using Microsoft.CodeAnalysis;

namespace Koto.Analyzers.Tests;

/// <summary>
/// KOTO003 — an error code written in the code is checked by the compiler, not on the rare path where the error
/// is first built. KOTO004 — a code that reads like "not found" but would answer 422.
/// </summary>
public class ErrorCodeTests
{
    [Fact]
    public void The_analyzer_checks_the_same_format_as_Error_itself()
    {
        ErrorCodeAnalyzer.Pattern.Should().Be(Koto.Domain.ErrorCode.Pattern);
    }

    [Fact]
    public async Task A_code_that_is_not_kebab_case_is_reported_where_it_is_written()
    {
        var found = await Analyzed.Source("""
            using Koto.Domain;
            public sealed record OrderMissing() : Error("Shop.OrderNotFound", "There is no such order.");
            """);

        var diagnostic = found.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("KOTO003");
        diagnostic.Code.Should().Be("\"Shop.OrderNotFound\"");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Message.Should().Be(
            "Error code 'Shop.OrderNotFound' must have at least three kebab-case segments separated by dots " +
            "(context.entity.problem), so building this error would throw. Write 'shop.order.not-found' instead.");
    }

    [Fact]
    public async Task A_code_with_two_segments_gets_a_three_segment_suggestion()
    {
        var found = await Analyzed.Source("""
            using System;
            using Koto.Domain;
            public sealed record OrderNotFound(Guid Id) : Error("shop.order-not-found", "There is no such order.");
            """);

        found.Should().ContainSingle().Which.Message.Should().EndWith("Write 'shop.order.not-found' instead.");
    }

    [Fact]
    public async Task A_code_with_nothing_to_suggest_shows_the_format()
    {
        var found = await Analyzed.Source("""
            using Koto.Domain;
            public sealed record Broken() : Error("oops", "Broken.");
            """);

        found.Should().ContainSingle().Which.Message.Should().EndWith("For example 'orders.order.not-found'.");
    }

    [Fact]
    public async Task A_code_passed_through_an_own_constructor_is_checked_where_the_literal_is()
    {
        var found = await Analyzed.Source("""
            using Koto.Domain;
            public sealed record Custom : Error
            {
                public Custom(string code) : base(code, "Custom.") { }
            }
            public static class Use
            {
                private const string Bad = "shop..order";
                public static Error First() => new Custom("Shop.Order.Gone");
                public static Error Second() => new Custom(Bad);
                public static Error Fine() => new Custom("shop.order.gone");
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO003", "\"Shop.Order.Gone\""),
            ("KOTO003", "Bad"));
    }

    [Fact]
    public async Task Valid_codes_and_codes_computed_at_run_time_are_left_alone()
    {
        var found = await Analyzed.Source("""
            using System;
            using Koto.Domain;
            public sealed record Fine(Guid Id) : Error("shop.order.not-found", $"There is no order {Id}.");
            public sealed record Computed(string Area) : Error(Area + ".order.refused", "Refused.");
            public sealed record Explicit : Error
            {
                public Explicit(string message) : base("validation.rule.failed", message) { }
            }
            """);

        found.Should().BeEmpty();
    }

    [Theory]
    [InlineData("shop.order.missing")]
    [InlineData("shop.order.unknown")]
    [InlineData("shop.order.does-not-exist")]
    [InlineData("shop.order.order-not-found")]
    public async Task A_code_that_reads_like_not_found_is_told_it_would_answer_422(string code)
    {
        var found = await Analyzed.Source($$"""
            using Koto.Domain;
            public sealed record OrderMissing() : Error("{{code}}", "There is no such order.");
            """);

        var diagnostic = found.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("KOTO004");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.Message.Should().Be(
            $"Error code '{code}' reads like 'not found', but only a code that ends in '.not-found' answers 404; " +
            "this one answers 422. Write 'shop.order.not-found'.");
    }

    [Fact]
    public async Task A_proper_not_found_code_is_fine()
    {
        var found = await Analyzed.Source("""
            using Koto.Domain;
            public sealed record OrderNotFound() : Error("shop.order.not-found", "There is no such order.");
            """);

        found.Should().BeEmpty();
    }
}
