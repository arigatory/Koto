using Koto.Domain;

namespace Meetups.Domain;

public sealed record MemberIsBanned(Guid MemberId) : Error("meetups.member.banned", "This member may not join meetups.");

/// <summary>What the club knows about a member when they join: a fact from outside the meetup.</summary>
public sealed record MemberStanding(MemberId Member, bool Banned)
{
    /// <summary>A member in good standing may join; a banned one may not.</summary>
    public Result MayJoin() => Banned ? new MemberIsBanned(Member.Value) : Result.Ok;
}

/// <summary>Rules that span meetups.</summary>
public static class Calendar
{
    /// <summary>Two meetups clash when they start at the same time.</summary>
    public static bool Clash(Meetup first, Meetup second) => first.StartsAt == second.StartsAt;
}
