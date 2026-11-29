using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Application.Tests;

public class EnrichedErrorTests
{
    private sealed record Full(int Capacity) : Error("test.meetup.full", "Full.");

    private sealed record FullWithHint(Error Cause, string Hint) : EnrichedError(Cause);

    private static IReadOnlyDictionary<string, object?> Details(int k) => new Dictionary<string, object?> { ["k"] = k };

    [Fact]
    public void Copies_code_and_message_from_inner()
    {
        var enriched = EnrichedError.From(new Full(5));

        enriched.Code.Should().Be("test.meetup.full");
        enriched.Message.Should().Be("Full.");
        enriched.Inner.Should().BeOfType<Full>();
        enriched.Field.Should().BeNull();
        enriched.Details.Should().BeEmpty();
    }

    [Fact]
    public void From_rejects_null()
    {
        ((Action)(() => EnrichedError.From(null!))).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void A_fuller_error_over_an_enriched_cause_collapses_to_a_single_layer()
    {
        var inner = new Full(5);
        var cause = inner.ForField("meetupId").WithDetails(("hint", "x"));

        var fuller = new FullWithHint(cause, "try tomorrow");

        fuller.Inner.Should().BeSameAs(inner);
        fuller.Field.Should().Be("meetupId");
        fuller.Details.Should().ContainKey("hint").WhoseValue.Should().Be("x");
    }

    [Fact]
    public void Equality_includes_field_and_details_structurally()
    {
        var left = new Full(1).ForField("f") with { Details = Details(1) };
        var same = new Full(1).ForField("f") with { Details = Details(1) };
        var otherField = new Full(1).ForField("g") with { Details = Details(1) };
        var otherDetails = new Full(1).ForField("f") with { Details = Details(2) };

        left.Should().Be(same);
        left.GetHashCode().Should().Be(same.GetHashCode());
        left.Should().NotBe(otherField);
        left.Should().NotBe(otherDetails);
    }

    [Fact]
    public void Is_an_error_and_fits_into_a_domain_result()
    {
        Result<int> result = new Full(1).ForField("x");

        result.FirstError.Should().BeOfType<EnrichedError>();
    }

    [Fact]
    public void With_expression_preserves_inner_and_type()
    {
        var enriched = EnrichedError.From(new Full(1)) with { Field = "x" };

        enriched.Inner.Should().BeOfType<Full>();
        enriched.Field.Should().Be("x");
    }
}
