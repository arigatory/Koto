using Koto.Domain;

namespace Meetups.Domain;

public sealed record MeetupId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static MeetupId New() => new(Guid.NewGuid());
}

public sealed record MemberId(Guid Value) : StronglyTypedId<Guid>(Value);

// Nothing in the fixture reacts to these yet.
[NoHandler]
public sealed record MeetupScheduled(MeetupId MeetupId) : DomainEvent;

[NoHandler]
public sealed record MemberJoined(MeetupId MeetupId, MemberId MemberId) : DomainEvent;

public sealed record MeetupInThePast(DateTimeOffset StartsAt)
    : Error("meetups.meetup.in-the-past", "A meetup cannot start in the past.");

public sealed record JoiningClosed(DateTimeOffset ClosedAt)
    : Error("meetups.meetup.joining-closed", "It is too late to join this meetup.");

public sealed record AlreadyJoined(Guid MemberId)
    : Error("meetups.member.already-joined", "This member has already joined.");

public sealed record MeetupFull(int Seats)
    : Error("meetups.meetup.full", "Every seat is taken.");

/// <summary>A gathering members can join.</summary>
public sealed class Meetup : AggregateRoot<MeetupId>
{
    /// <summary>A meetup seats at most this many members.</summary>
    public const int Seats = 2;

    /// <summary>Members may join until this long before the start.</summary>
    public static readonly TimeSpan JoiningCloses = TimeSpan.FromMinutes(90);

    private readonly List<MemberId> _members = [];

    private Meetup(MeetupId id, Title title, DateTimeOffset startsAt) : base(id)
    {
        Title = title;
        StartsAt = startsAt;
    }

    public Title Title { get; private set; }

    public DateTimeOffset StartsAt { get; }

    /// <summary>Puts a meetup on the calendar.</summary>
    public static Result<Meetup> Schedule(Title title, DateTimeOffset startsAt, DateTimeOffset now)
    {
        if (startsAt <= now) return new MeetupInThePast(startsAt);

        var meetup = new Meetup(MeetupId.New(), title, startsAt);
        meetup.AddDomainEvent(new MeetupScheduled(meetup.Id));
        return meetup;
    }

    /// <summary>A member takes a seat.</summary>
    public Result Join(MemberId member, DateTimeOffset now)
    {
        if (now > StartsAt - JoiningCloses) return new JoiningClosed(StartsAt - JoiningCloses);
        if (_members.Contains(member)) return new AlreadyJoined(member.Value);
        if (_members.Count >= Seats) return new MeetupFull(Seats);

        _members.Add(member);
        AddDomainEvent(new MemberJoined(Id, member));
        return Result.Ok;
    }

    public void Rename(Title title) => Title = title;
}
