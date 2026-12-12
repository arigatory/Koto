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

    [Theory]
    [InlineData("shop.address.missing-postcode")]
    [InlineData("billing.price.unknown-currency")]
    [InlineData("shop.order.postcode-missing")]
    [InlineData("shop.order.absent-minded")]
    public async Task A_code_that_only_mentions_a_missing_part_is_not_not_found(string code)
    {
        // rereview-core Н8: a refusal about a part of the request is not "there is no such thing".
        var found = await Analyzed.Source($$"""
            using Koto.Domain;
            public sealed record Refused() : Error("{{code}}", "Refused.");
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_parameter_named_code_that_does_not_reach_the_error_code_is_not_checked()
    {
        // rereview-core Н8: the payment provider's own code goes into the message, not into Error(code, …).
        var found = await Analyzed.Source("""
            using Koto.Domain;
            public sealed record ProviderRejected : Error
            {
                public ProviderRejected(string code) : base("payments.provider.rejected", $"The provider said {code}.") => ProviderCode = code;
                public string ProviderCode { get; }
            }
            public sealed record Declined(string Code) : Error("payments.card.declined", $"Declined: {Code}.");
            public static class Use
            {
                public static Error Rejected() => new ProviderRejected("E42");
                public static Error Card() => new Declined("51");
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_code_that_reaches_the_base_through_a_chain_of_constructors_is_checked()
    {
        var found = await Analyzed.Source("""
            using Koto.Domain;
            public abstract record Coded(string Kind, string Text) : Error(Kind, Text);
            public sealed record Gone(string What) : Coded(What, "Gone.");
            public sealed record Renamed : Error
            {
                public Renamed(string message, string area) : this(area, message, 0) { }
                private Renamed(string area, string message, int _) : base(area, message) { }
            }
            public static class Use
            {
                public static Error First() => new Gone("Shop.Gone");
                public static Error Second() => new Renamed("Renamed.", "shop..renamed");
                public static Error Fine() => new Renamed("shop.order.renamed", "renamed.wrong.but-a-message");
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO003", "\"Shop.Gone\""),
            ("KOTO003", "\"shop..renamed\""));
    }

    [Fact]
    public async Task A_record_declared_in_another_file_is_followed_there()
    {
        var found = await Analyzed.Sources([
            """
            using Koto.Domain;
            public sealed record Custom : Error
            {
                public Custom(string code, string note) : base(code, $"Custom: {note}.") { }
            }
            """,
            """
            using Koto.Domain;
            public static class Use
            {
                public static Error First() => new Custom("Shop.Custom", "E42");
            }
            """]);

        found.Select(f => (f.Id, f.Code)).Should().Equal(("KOTO003", "\"Shop.Custom\""));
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
