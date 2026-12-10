using AwesomeAssertions;
using Koto.Testing.Catalog;
using Meetups.Application;
using Meetups.Domain;

namespace Koto.Testing.Tests;

/// <summary>
/// The map says what each rule does, not only that it exists: which errors an operation refuses with and which
/// events it raises, what a command may answer and with which HTTP status — all read from the compiled code.
/// </summary>
public class DomainMapBehaviourTests
{
    private static readonly string Map = DomainMap.Describe(typeof(Meetup).Assembly);

    [Fact]
    public void An_operation_lists_its_refusals_in_the_order_of_the_code_and_the_events_it_raises()
    {
        Map.Should().Contain("""
            - `Join(MemberId member, DateTimeOffset now)` → `Result` — A member takes a seat.
              - refuses: `JoiningClosed`, `AlreadyJoined`, `MeetupFull`
              - raises: `MemberJoined`
            """);
        Map.Should().Contain("""
            - `Schedule(Title title, DateTimeOffset startsAt, DateTimeOffset now)` → `Result<Meetup>` — Puts a meetup on the calendar.
              - refuses: `MeetupInThePast`
              - raises: `MeetupScheduled`
            """);
    }

    [Fact]
    public void An_operation_that_neither_refuses_nor_raises_is_a_single_line()
    {
        Map.Should().Contain("- `Rename(Title title)` → `void`\n");
    }

    [Fact]
    public void A_factory_of_a_value_object_lists_its_refusals()
    {
        Map.Should().Contain("""
            - `Title` — What a meetup is called.
              - `Create(string text)` → `Result<Title>`
                - refuses: `TitleIsBlank`, `TitleIsTooLong`
              - `MaxLength` = 60 — A title is at most this long.
            """);
    }

    [Fact]
    public void A_span_of_time_reads_as_words()
    {
        Map.Should().Contain("- `JoiningCloses` = 1 hour 30 minutes — Members may join until this long before the start.");
    }

    [Fact]
    public void The_error_catalog_says_which_HTTP_status_each_error_answers()
    {
        Map.Should().Contain("| Code | HTTP | Error | Details |");
        Map.Should().Contain("| `meetups.meetup.not-found` | 404 | `MeetupNotFound` | `meetupId`: Guid |");
        Map.Should().Contain("| `meetups.member.already-joined` | 409 | `AlreadyJoined` | `memberId`: Guid |");
        Map.Should().Contain("| `meetups.meetup.full` | 422 | `MeetupFull` | `seats`: int |");
    }

    [Fact]
    public void A_command_lists_every_answer_with_its_status_field_and_origin()
    {
        Section("### ScheduleMeetupCommand").Should().Be("""
            ### ScheduleMeetupCommand

            `ScheduleMeetupCommand(string Title, DateTimeOffset StartsAt, string? Note)` → `Guid` — Puts a meetup on the calendar.

            Calls `Title.Create`, `Meetup.Schedule`. Raises `MeetupScheduled`.

            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `general.value.is-required` | 400 | `title`, `startsAt` | `ValueIsRequired` | binding |
            | `meetups.title.blank` | 422 | `title` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 422 | `title` | `TitleIsTooLong` | `Title.Create` |
            | `validation.…` | 400 | `note` | rule `MaximumLength` | validator |
            | `meetups.slot.already-taken` | 409 | `startsAt` | `SlotAlreadyTaken` | handler |
            | `meetups.meetup.in-the-past` | 422 |  | `MeetupInThePast` | `Meetup.Schedule` |

            """);
    }

    [Fact]
    public void An_error_the_handler_enriches_is_shown_in_its_fuller_form()
    {
        Section("### JoinMeetupCommand").Should().Contain("""
            | `meetups.meetup.full` | 422 |  | `MeetupFullWithAlternative` (enriches `MeetupFull`) | `Meetup.Join` |
            """);
        Section("### QuickJoinCommand").Should().Contain("""
            | `meetups.meetup.full` | 422 |  | `MeetupFull` | `Meetup.Join` |
            """);
    }

    [Fact]
    public void A_factory_whose_value_the_handler_reads_at_once_answers_nothing_of_its_own()
    {
        // Title.Create(...).Value would throw rather than answer: the refusals come from the validator only.
        Section("### RenameMeetupCommand").Should().EndWith("""
            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `general.value.is-required` | 400 | `meetupId`, `title` | `ValueIsRequired` | binding |
            | `meetups.title.blank` | 422 | `title` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 422 | `title` | `TitleIsTooLong` | `Title.Create` |
            | `meetups.meetup.not-found` | 404 |  | `MeetupNotFound` | handler |

            """);
    }

    [Fact]
    public void A_query_lists_its_answers_too()
    {
        Section("### GetMeetupTitleQuery").Should().Be("""
            ### GetMeetupTitleQuery

            `GetMeetupTitleQuery(Guid MeetupId)` → `string`

            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `meetups.meetup.not-found` | 404 |  | `MeetupNotFound` | handler |

            """);
    }

    [Fact]
    public void The_map_shows_the_status_the_API_answers()
    {
        // One classifier (ErrorHttpStatus) for both: a rate limit is 429 and an unavailable upstream 503 in the map too.
        Map.Should().Contain("| `meetups.member.rate-limited` | 429 | `TooManyMeetupsToday` |  |");
        Map.Should().Contain("| `meetups.calendar.upstream-unavailable` | 503 | `CalendarDown` |  |");
    }

    [Fact]
    public void ForField_binds_the_result_it_is_called_on_and_no_answer_is_listed_twice()
    {
        Section("### RetitleMeetupCommand").Should().EndWith("""
            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `general.value.is-required` | 400 | `meetupId`, `title`, `subtitle` | `ValueIsRequired` | binding |
            | `meetups.title.blank` | 422 | `title` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 422 | `title` | `TitleIsTooLong` | `Title.Create` |
            | `meetups.title.blank` | 422 | `subtitle` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 422 | `subtitle` | `TitleIsTooLong` | `Title.Create` |
            | `meetups.calendar.upstream-unavailable` | 503 |  | `CalendarDown` | handler |
            | `meetups.member.rate-limited` | 429 |  | `TooManyMeetupsToday` | handler |

            """);
    }

    [Fact]
    public void ForField_binds_the_result_it_is_called_on_in_an_async_handler_too()
    {
        Section("### RetitleMeetupLaterCommand").Should().EndWith("""
            | `meetups.title.blank` | 422 | `title` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 422 | `title` | `TitleIsTooLong` | `Title.Create` |
            | `meetups.title.blank` | 422 | `subtitle` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 422 | `subtitle` | `TitleIsTooLong` | `Title.Create` |
            | `meetups.slot.already-taken` | 409 | `subtitle` | `SlotAlreadyTaken` | handler |

            """);
    }

    [Fact]
    public void An_error_the_validator_answers_first_is_not_listed_again_with_another_status()
    {
        // reprobe-b N8: the handler parses the number again, but the validator has refused it already — one row; its status is the one of its code, whoever answers.
        // An int is never absent from the validator's view: only the binding requires it.
        Section("### ResizeMeetupCommand").Should().EndWith("""
            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `general.value.is-required` | 400 | `meetupId`, `seats` | `ValueIsRequired` | binding |
            | `meetups.capacity.negative` | 422 | `seats` | `CapacityIsNegative` | `Capacity.Create` |

            """);
    }

    [Fact]
    public void Facts_and_rules_outside_the_aggregates_have_a_section_of_their_own()
    {
        // reprobe-a Н5: a rule at the seam of two aggregates, or a fact from outside, is part of the domain too.
        Map.Should().Contain("""
            ## Domain services and facts

            - `Calendar` — Rules that span meetups.
              - `Clash(Meetup first, Meetup second)` → `bool` — Two meetups clash when they start at the same time.
            - `MemberStanding(MemberId Member, bool Banned)` — What the club knows about a member when they join: a fact from outside the meetup.
              - `MayJoin()` → `Result` — A member in good standing may join; a banned one may not.
                - refuses: `MemberIsBanned`
            """);
        Section("### JoinAsMemberCommand").Should().Contain("Calls `MemberStanding.MayJoin`.")
            .And.Contain("| `meetups.member.banned` | 422 |  | `MemberIsBanned` | `MemberStanding.MayJoin` |");
    }

    [Fact]
    public void A_query_has_no_binding_row()
    {
        Section("### GetMeetupTitleQuery").Should().NotContain("binding");
    }

    [Fact]
    public void The_map_says_how_it_was_read()
    {
        Map.Should().Contain("read from the compiled code");
        Map.Should().Contain("calls through an interface");
    }

    private static string Section(string heading)
    {
        var start = Map.IndexOf(heading + "\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the map should have a section '{heading}'");
        var end = Map.IndexOf("\n#", start + heading.Length, StringComparison.Ordinal);
        return end < 0 ? Map[start..] : Map[start..(end + 1)][..^1];
    }
}
