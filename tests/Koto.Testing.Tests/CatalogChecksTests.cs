using AwesomeAssertions;
using Koto.Domain;
using Koto.Testing.Assertions;
using Koto.Testing.Catalog;
using Meetups.Application;
using Meetups.Domain;
using PureDomain.Orders;

namespace Koto.Testing.Tests;

/// <summary>
/// Two checks of the error catalog that read compiled code: every error is named in a test, and every error that
/// has a fuller form is enriched by the handlers that can answer it.
/// </summary>
public class CatalogChecksTests
{
    // ── Coverage ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_catalog_whose_every_error_is_asserted_somewhere_is_covered()
    {
        // This test project asserts both errors of PureDomain (OrderAlreadyCancelled, InsufficientFunds).
        var check = () => ErrorCatalog.ShouldBeCovered(typeof(CatalogChecksTests).Assembly, typeof(Order).Assembly);

        check.Should().NotThrow();
    }

    [Fact]
    public void An_error_no_test_names_is_reported_with_the_assertion_to_write()
    {
        var check = () => ErrorCatalog.ShouldBeCovered(typeof(CatalogChecksTests).Assembly, typeof(Meetup).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("TitleIsBlank (meetups.title.blank)");
        message.Should().Contain("MeetupInThePast (meetups.meetup.in-the-past)");
        message.Should().Contain("Write a test that ends in .Should().BeFailureWith<");
    }

    [Fact]
    public void HaveError_counts_as_naming_an_error_too()
    {
        Result refused = new JoiningClosed(DateTimeOffset.UnixEpoch);
        refused.Should().HaveError<JoiningClosed>();

        var check = () => ErrorCatalog.ShouldBeCovered(typeof(CatalogChecksTests).Assembly, typeof(Meetup).Assembly);

        check.Should().Throw<InvalidOperationException>().Which.Message.Should().NotContain("JoiningClosed");
    }

    [Fact]
    public void Only_code_a_test_runs_counts()
    {
        // rereview-core Н10, reprobe-a Н3: a helper nobody calls and a skipped test name errors, but nothing runs them.
        var check = () => ErrorCatalog.ShouldBeCovered(typeof(CatalogChecksTests).Assembly, typeof(Meetup).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("CalendarDown (meetups.calendar.upstream-unavailable)");
        message.Should().Contain("TooManyMeetupsToday (meetups.member.rate-limited)");
    }

    [Fact]
    public void A_helper_a_test_calls_and_a_check_by_code_count()
    {
        NamesTheSlot(new SlotAlreadyTaken(DateTimeOffset.UnixEpoch));
        Result refused = new CapacityIsNegative(-1);
        refused.Should().BeFailureWith("meetups.capacity.negative");

        var check = () => ErrorCatalog.ShouldBeCovered(typeof(CatalogChecksTests).Assembly, typeof(Meetup).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().NotContain("SlotAlreadyTaken");
        message.Should().NotContain("CapacityIsNegative");
    }

    [Fact(Skip = "Names an error without running: a skipped test covers nothing.")]
    public void Skipped()
    {
        Result refused = new TooManyMeetupsToday();
        refused.Should().BeFailureWith<TooManyMeetupsToday>();
    }

    private static void NamesTheSlot(Error error)
    {
        Result refused = error;
        refused.Should().BeFailureWith<SlotAlreadyTaken>();
    }

    // Not a test, and no test calls it.
    internal static class NeverRuns
    {
        public static void Name(Result refused) => refused.Should().BeFailureWith<CalendarDown>();
    }

    [Fact]
    public void Coverage_needs_a_test_assembly_and_at_least_one_catalog()
    {
        var noCatalog = () => ErrorCatalog.ShouldBeCovered(typeof(CatalogChecksTests).Assembly);

        noCatalog.Should().Throw<ArgumentException>();
    }

    // ── Enrichment ─────────────────────────────────────────────────────────────

    [Fact]
    public void A_handler_that_can_answer_an_error_without_its_fuller_form_is_reported()
    {
        var check = () => ErrorCatalog.EnrichmentShouldBeComplete(typeof(Meetup).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("QuickJoinHandler can answer MeetupFull (from Meetup.Join), but MeetupFullWithAlternative adds data clients rely on");
        message.Should().Contain("errors.Enrich<MeetupFull>(x => new MeetupFullWithAlternative(x, …))");
        message.Should().NotContain("JoinMeetupHandler");
    }

    [Fact]
    public void A_catalog_without_fuller_forms_has_nothing_to_enrich()
    {
        var check = () => ErrorCatalog.EnrichmentShouldBeComplete(typeof(Order).Assembly);

        check.Should().NotThrow();
    }
}
