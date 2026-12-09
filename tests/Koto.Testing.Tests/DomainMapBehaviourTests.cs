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
            | `meetups.title.blank` | 400 | `title` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 400 | `title` | `TitleIsTooLong` | `Title.Create` |
            | `general.value.is-required` | 400 | `title` | `ValueIsRequired` | validator |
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
            | `meetups.title.blank` | 400 | `title` | `TitleIsBlank` | `Title.Create` |
            | `meetups.title.too-long` | 400 | `title` | `TitleIsTooLong` | `Title.Create` |
            | `general.value.is-required` | 400 | `title` | `ValueIsRequired` | validator |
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
