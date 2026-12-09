using FluentValidation;
using Koto.Application;
using Koto.Domain;
using Koto.Validation;
using Meetups.Domain;

namespace Meetups.Application;

public interface IMeetupRepository : IRepository<Meetup, MeetupId>
{
    Task<bool> IsSlotTakenAsync(DateTimeOffset startsAt, CancellationToken ct = default);
}

public sealed record MeetupNotFound(Guid MeetupId) : Error("meetups.meetup.not-found", "There is no such meetup.");

public sealed record SlotAlreadyTaken(DateTimeOffset StartsAt)
    : Error("meetups.slot.already-taken", "Another meetup starts at this time.");

/// <summary>A full meetup, with another one the member could join instead.</summary>
public sealed record MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeId) : EnrichedError(Cause);

// ── Schedule ───────────────────────────────────────────────────────────────

/// <summary>Puts a meetup on the calendar.</summary>
public sealed record ScheduleMeetupCommand(string Title, DateTimeOffset StartsAt, string? Note) : ICommand<Guid>;

public sealed class ScheduleMeetupValidator : AbstractValidator<ScheduleMeetupCommand>
{
    public ScheduleMeetupValidator()
    {
        RuleFor(command => command.Title).MustBeValueObject(Title.Create);
        RuleFor(command => command.Note).MaximumLength(200);
    }
}

public sealed class ScheduleMeetupHandler(IMeetupRepository meetups, TimeProvider clock)
    : ICommandHandler<ScheduleMeetupCommand, Guid>
{
    public async Task<AppResult<Guid>> HandleAsync(ScheduleMeetupCommand command, CancellationToken ct = default)
    {
        var title = Title.Create(command.Title);
        if (title.IsFailure) return title.Errors.ForField(nameof(command.Title));

        if (await meetups.IsSlotTakenAsync(command.StartsAt, ct).ConfigureAwait(false))
            return new SlotAlreadyTaken(command.StartsAt).ForField(nameof(command.StartsAt));

        var scheduled = Meetup.Schedule(title.Value, command.StartsAt, clock.GetUtcNow());
        if (scheduled.IsFailure) return scheduled.Errors;

        meetups.Add(scheduled.Value);
        return scheduled.Value.Id.Value;
    }
}

// ── Join ───────────────────────────────────────────────────────────────────

/// <summary>A member joins a meetup; a full meetup offers another one.</summary>
public sealed record JoinMeetupCommand(Guid MeetupId, Guid MemberId) : ICommand;

public sealed class JoinMeetupHandler(IMeetupRepository meetups, TimeProvider clock) : ICommandHandler<JoinMeetupCommand>
{
    public async Task<AppResult> HandleAsync(JoinMeetupCommand command, CancellationToken ct = default)
    {
        var meetup = await meetups.GetByIdAsync(new MeetupId(command.MeetupId), ct).ConfigureAwait(false);
        if (meetup is null) return new MeetupNotFound(command.MeetupId);

        var joined = meetup.Join(new MemberId(command.MemberId), clock.GetUtcNow());
        if (joined.IsFailure)
            return joined.Errors.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, Guid.Empty));

        return AppResult.Ok;
    }
}

/// <summary>The same as joining, written without the alternative a full meetup should offer.</summary>
public sealed record QuickJoinCommand(Guid MeetupId, Guid MemberId) : ICommand;

public sealed class QuickJoinHandler(IMeetupRepository meetups, TimeProvider clock) : ICommandHandler<QuickJoinCommand>
{
    public async Task<AppResult> HandleAsync(QuickJoinCommand command, CancellationToken ct = default)
    {
        var meetup = await meetups.GetByIdAsync(new MeetupId(command.MeetupId), ct).ConfigureAwait(false);
        if (meetup is null) return new MeetupNotFound(command.MeetupId);

        return meetup.Join(new MemberId(command.MemberId), clock.GetUtcNow());
    }
}

// ── Read ───────────────────────────────────────────────────────────────────

public sealed record GetMeetupTitleQuery(Guid MeetupId) : IQuery<string>;

public sealed class GetMeetupTitleHandler(IMeetupRepository meetups) : IQueryHandler<GetMeetupTitleQuery, string>
{
    public async Task<AppResult<string>> HandleAsync(GetMeetupTitleQuery query, CancellationToken ct = default)
    {
        var meetup = await meetups.GetByIdAsync(new MeetupId(query.MeetupId), ct).ConfigureAwait(false);
        if (meetup is null) return new MeetupNotFound(query.MeetupId);

        return meetup.Title.Text;
    }
}
