using AwesomeAssertions;
using Koto.Domain;

namespace Koto.Application.Tests;

public class ErrorEnrichmentTests
{
    private static readonly Error A = new TestError("test.enrich.a", "A");
    private static readonly Error B = new TestError("test.enrich.b", "B");

    [Fact]
    public void ForField_sets_field_on_every_error()
    {
        var list = new ErrorList<Error>([A, B]);

        var enriched = list.ForField("Email");

        enriched.Should().HaveCount(2);
        enriched.Should().AllSatisfy(e => e.Field.Should().Be("Email"));
        enriched[0].Inner.Should().BeSameAs(A);
    }

    private sealed record MeetupFull(int Capacity) : Error("test.meetup.full", "The meetup is full.");

    private sealed record MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeMeetupId) : EnrichedError(Cause);

    [Fact]
    public void From_wraps_a_plain_error_without_additions()
    {
        var enriched = EnrichedError.From(A);

        enriched.Inner.Should().BeSameAs(A);
        enriched.Field.Should().BeNull();
        enriched.Details.Should().BeEmpty();
    }

    [Fact]
    public void From_returns_an_already_enriched_error_as_it_is_keeping_its_type()
    {
        var bound = A.ForField("X");
        var fuller = new MeetupFullWithAlternative(new MeetupFull(8), Guid.NewGuid());

        EnrichedError.From(bound).Should().BeSameAs(bound);
        EnrichedError.From(fuller).Should().BeSameAs(fuller);
    }

    [Fact]
    public void Enrich_replaces_the_named_error_with_the_fuller_one_and_passes_the_rest_on()
    {
        var alternative = Guid.NewGuid();
        var bound = B.ForField("seat");
        var errors = new ErrorList<Error>([new MeetupFull(8), A, bound]);

        var enriched = errors.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alternative));

        enriched[0].Should().BeOfType<MeetupFullWithAlternative>().Which.AlternativeMeetupId.Should().Be(alternative);
        enriched[1].Inner.Should().BeSameAs(A);
        enriched[2].Should().BeSameAs(bound);
    }

    [Fact]
    public void Enrich_infers_the_error_type_from_the_lambda_and_is_a_handler_answer()
    {
        var joined = Result.Failure(new MeetupFull(8));
        var alternative = Guid.NewGuid();

        AppResult answer = joined.Errors.Enrich((MeetupFull full) => new MeetupFullWithAlternative(full, alternative));

        answer.FirstError.Should().BeOfType<MeetupFullWithAlternative>();
        ErrorDetails.Of(answer.FirstError).Should().Contain("capacity", 8).And.Contain("alternativeMeetupId", alternative);
    }

    [Fact]
    public void Enrich_leaves_a_list_without_that_error_unchanged()
    {
        var errors = new ErrorList<Error>([A, B]);

        var enriched = errors.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, Guid.NewGuid()));

        enriched.Select(e => e.Inner).Should().ContainInOrder(A, B);
    }

    [Fact]
    public void Error_verbs_compose_without_double_wrapping()
    {
        var enriched = A.ForField("f").WithDetails(("a", 1), ("b", "x"));

        enriched.Field.Should().Be("f");
        enriched.Details.Should().HaveCount(2);
        enriched.Inner.Should().BeSameAs(A);
    }

    [Fact]
    public void ForField_on_already_enriched_replaces_field()
    {
        var enriched = A.ForField("old").ForField("new");

        enriched.Field.Should().Be("new");
        enriched.Inner.Should().BeSameAs(A);
    }

    [Fact]
    public void Result_ForField_keeps_success_value()
    {
        Result<int>.Success(1).ForField("x").Value.Should().Be(1);
    }

    [Fact]
    public void Result_ForField_enriches_all_errors_and_stays_a_domain_result()
    {
        var result = Result<int>.Failure([A, B]).ForField("x");

        result.IsFailure.Should().BeTrue();
        result.Errors.Should().HaveCount(2);
        result.Errors.Should().AllSatisfy(e => e.Should().BeOfType<EnrichedError>().Which.Field.Should().Be("x"));
    }
}
