using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Fakes;
using Koto.Testing.Scenarios;
using Koto.Validation;
using Meetups.Application;
using Meetups.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Tests;

/// <summary>
/// A scenario plays commands one after another through the real pipeline and checks each outcome. Rules that are
/// right one by one can still contradict each other; a story of several steps shows it.
/// </summary>
public class ScenarioTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed class InMemoryMeetups(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Meetup, MeetupId>(unitOfWork), IMeetupRepository
    {
        public Task<bool> IsSlotTakenAsync(DateTimeOffset startsAt, CancellationToken ct = default) =>
            Task.FromResult(Where(meetup => meetup.StartsAt == startsAt).Any());
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static Scenario Meetups()
    {
        var assembly = typeof(JoinMeetupHandler).Assembly;
        var services = new ServiceCollection()
            .AddKotoInMemoryPersistence()
            .AddScoped<IMeetupRepository, InMemoryMeetups>()
            .AddSingleton<TimeProvider>(new Clock(Noon))
            .AddKotoApplication(behaviors => behaviors.AddValidationBehavior().AddTransactionBehavior(), assembly)
            .AddKotoValidation(assembly);
        return new Scenario(services.BuildServiceProvider());
    }

    [Fact]
    public async Task Steps_run_in_order_and_hand_their_values_on()
    {
        var meetups = Meetups();

        var coffee = await meetups.Succeeds(new ScheduleMeetupCommand("Coffee", Noon.AddDays(1), Note: null));
        await meetups.Succeeds(new JoinMeetupCommand(coffee, Guid.NewGuid()));
        var title = await meetups.Succeeds(new GetMeetupTitleQuery(coffee));

        title.Should().Be("Coffee");
    }

    [Fact]
    public async Task An_expected_refusal_gives_the_rule_and_its_data()
    {
        var meetups = Meetups();
        var coffee = await meetups.Succeeds(new ScheduleMeetupCommand("Coffee", Noon.AddDays(1), Note: null));
        await meetups.Succeeds(new JoinMeetupCommand(coffee, Guid.NewGuid()));
        await meetups.Succeeds(new JoinMeetupCommand(coffee, Guid.NewGuid()));

        var full = await meetups.Fails<MeetupFull>(new JoinMeetupCommand(coffee, Guid.NewGuid()));

        full.Seats.Should().Be(Meetup.Seats);
    }

    [Fact]
    public async Task A_refusal_can_be_named_by_its_code_and_validation_takes_part()
    {
        var meetups = Meetups();

        await meetups.Fails(new ScheduleMeetupCommand(Title: null!, Noon.AddDays(1), Note: null), "general.value.is-required");
        await meetups.Fails<MeetupNotFound>(new GetMeetupTitleQuery(Guid.NewGuid()));
    }

    [Fact]
    public async Task An_expected_refusal_is_found_among_all_the_errors_not_only_the_first()
    {
        // rereview-core Н10: Result.Traverse answers every refusal; the expected one may come second.
        var meetups = Meetups();
        var plan = new PlanMeetupsCommand(["", new string('x', Title.MaxLength + 1)]);

        var tooLong = await meetups.Fails<TitleIsTooLong>(plan);
        await meetups.Fails(plan, "meetups.title.too-long");

        tooLong.MaxLength.Should().Be(Title.MaxLength);
    }

    [Fact]
    public async Task A_step_that_goes_differently_fails_the_test_and_tells_the_story_so_far()
    {
        var meetups = Meetups();
        var coffee = await meetups.Succeeds(new ScheduleMeetupCommand("Coffee", Noon.AddDays(1), Note: null));
        var ann = Guid.NewGuid();
        await meetups.Succeeds(new JoinMeetupCommand(coffee, ann));

        var again = () => meetups.Succeeds(new JoinMeetupCommand(coffee, ann));

        var failure = await again.Should().ThrowAsync<Exception>();
        failure.Which.Message.Should()
            .Contain("Step 3 was expected to succeed, but it failed with meetups.member.already-joined (AlreadyJoined).")
            .And.Contain("1. ScheduleMeetupCommand { Title = Coffee")
            .And.Contain("→ succeeded")
            .And.Contain("3. JoinMeetupCommand { MeetupId = " + coffee)
            .And.Contain("→ failed: meetups.member.already-joined");
    }

    [Fact]
    public async Task An_expected_refusal_that_does_not_come_fails_the_test()
    {
        var meetups = Meetups();
        var coffee = await meetups.Succeeds(new ScheduleMeetupCommand("Coffee", Noon.AddDays(1), Note: null));

        var join = () => meetups.Fails<MeetupFull>(new JoinMeetupCommand(coffee, Guid.NewGuid()));

        (await join.Should().ThrowAsync<Exception>()).Which.Message.Should()
            .Contain("Step 2 was expected to fail with MeetupFull, but it succeeded.");
    }

    [Fact]
    public async Task A_different_refusal_is_named_in_the_failure()
    {
        var meetups = Meetups();

        var query = () => meetups.Fails<MeetupFull>(new GetMeetupTitleQuery(Guid.NewGuid()));

        (await query.Should().ThrowAsync<Exception>()).Which.Message.Should()
            .Contain("Step 1 was expected to fail with MeetupFull, but it failed with meetups.meetup.not-found (MeetupNotFound).");
    }

    [Fact]
    public async Task The_story_can_be_printed()
    {
        var meetups = Meetups();
        await meetups.Fails<MeetupNotFound>(new GetMeetupTitleQuery(Guid.Empty));

        meetups.ToString().Should().StartWith("1. GetMeetupTitleQuery { MeetupId = 00000000-0000-0000-0000-000000000000 } → failed: meetups.meetup.not-found");
    }
}
