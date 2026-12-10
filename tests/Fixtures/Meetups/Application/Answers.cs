using FluentValidation;
using Koto.Application;
using Koto.Domain;
using Koto.Validation;
using Meetups.Domain;

namespace Meetups.Application;

// Shapes of handlers the map has to read right (rereview-core Н4, Н5; reprobe-b N8).

public sealed record CalendarDown() : Error("meetups.calendar.upstream-unavailable", "The calendar does not answer.");

public sealed record TooManyMeetupsToday() : Error("meetups.member.rate-limited", "Too many meetups today.");

/// <summary>Two values parsed first, then checked one after another: each is bound to its own field.</summary>
public sealed record RetitleMeetupCommand(Guid MeetupId, string Title, string Subtitle) : ICommand;

public sealed class RetitleMeetupHandler : ICommandHandler<RetitleMeetupCommand>
{
    public Task<AppResult> HandleAsync(RetitleMeetupCommand command, CancellationToken ct = default)
    {
        var title = Title.Create(command.Title);
        var subtitle = Title.Create(command.Subtitle);
        if (title.IsFailure) return Task.FromResult<AppResult>(title.Errors.ForField(nameof(command.Title)));
        if (subtitle.IsFailure) return Task.FromResult<AppResult>(subtitle.Errors.ForField(nameof(command.Subtitle)));
        if (command.MeetupId == Guid.Empty) return Task.FromResult<AppResult>(new CalendarDown());
        return Task.FromResult<AppResult>(new TooManyMeetupsToday());
    }
}

/// <summary>A number checked by the validator and parsed again by the handler.</summary>
public sealed record ResizeMeetupCommand(Guid MeetupId, int Seats) : ICommand;

public sealed class ResizeMeetupValidator : AbstractValidator<ResizeMeetupCommand>
{
    public ResizeMeetupValidator() =>
        RuleFor(command => command.Seats).MustBeValueObject(Capacity.Create);
}

public sealed class ResizeMeetupHandler : ICommandHandler<ResizeMeetupCommand>
{
    public async Task<AppResult> HandleAsync(ResizeMeetupCommand command, CancellationToken ct = default)
    {
        await Task.Yield();
        var capacity = Capacity.Create(command.Seats);
        if (capacity.IsFailure) return capacity.Errors;
        return AppResult.Ok;
    }
}

/// <summary>The same in an async handler: its locals live in fields of the state machine.</summary>
public sealed record RetitleMeetupLaterCommand(Guid MeetupId, string Title, string Subtitle) : ICommand;

public sealed class RetitleMeetupLaterHandler : ICommandHandler<RetitleMeetupLaterCommand>
{
    public async Task<AppResult> HandleAsync(RetitleMeetupLaterCommand command, CancellationToken ct = default)
    {
        var title = Title.Create(command.Title);
        await Task.Yield();
        var subtitle = Title.Create(command.Subtitle);
        if (title.IsFailure) return title.Errors.ForField(nameof(command.Title));
        if (subtitle.IsFailure) return subtitle.Errors.ForField(nameof(command.Subtitle));
        if (title.Value == subtitle.Value) return new SlotAlreadyTaken(DateTimeOffset.UnixEpoch).ForField(nameof(command.Subtitle));
        return AppResult.Ok;
    }
}

/// <summary>Several titles at once: every refusal comes back, not only the first.</summary>
public sealed record PlanMeetupsCommand(IReadOnlyList<string> Titles) : ICommand;

public sealed class PlanMeetupsHandler : ICommandHandler<PlanMeetupsCommand>
{
    public Task<AppResult> HandleAsync(PlanMeetupsCommand command, CancellationToken ct = default)
    {
        var titles = Result.Traverse(command.Titles, Title.Create);
        return Task.FromResult<AppResult>(titles.IsFailure ? titles.Errors.ForField(nameof(command.Titles)) : AppResult.Ok);
    }
}

/// <summary>A member joins after the club has said whether they may.</summary>
public sealed record JoinAsMemberCommand(Guid MeetupId, Guid MemberId, bool Banned) : ICommand;

public sealed class JoinAsMemberHandler : ICommandHandler<JoinAsMemberCommand>
{
    public Task<AppResult> HandleAsync(JoinAsMemberCommand command, CancellationToken ct = default)
    {
        var standing = new MemberStanding(new MemberId(command.MemberId), command.Banned);
        return Task.FromResult<AppResult>(standing.MayJoin());
    }
}
