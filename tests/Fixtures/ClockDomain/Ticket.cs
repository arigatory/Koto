using Koto.Domain;

namespace ClockDomain;

// An id type is where a new identity is made: Guid.NewGuid() is fine here.
public sealed record TicketId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static TicketId New() => new(Guid.NewGuid());
}

public sealed class Ticket : AggregateRoot<TicketId>
{
    private Ticket(TicketId id, DateTimeOffset openedAt) : base(id) => OpenedAt = openedAt;

    public DateTimeOffset OpenedAt { get; }

    // Clean: the time comes in as a parameter.
    public static Ticket Open(DateTimeOffset now) => new(TicketId.New(), now);

    public bool IsOverdue(DateTimeOffset now) => now - OpenedAt > TimeSpan.FromDays(3);

    // Each of these reads something the caller should have passed in.
    public static Ticket OpenNow() => new(TicketId.New(), DateTimeOffset.UtcNow);

    public Guid NewCorrelation() => Guid.NewGuid();

    public Func<DateTime> Later() => () => DateTime.Now;

    public async Task<DateTimeOffset> AskAsync()
    {
        await Task.Yield();
        return TimeProvider.System.GetUtcNow();
    }

    public bool OpenedToday() => OpenedAt.Date == Calendar.Today();
}

internal static class Calendar
{
    public static DateTime Today() => DateTime.Today;
}
