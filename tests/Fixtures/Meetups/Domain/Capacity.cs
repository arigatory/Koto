using Koto.Domain;

namespace Meetups.Domain;

public sealed record CapacityIsNegative(int Seats) : Error("meetups.capacity.negative", "A meetup cannot have fewer than no seats.");

/// <summary>How many members a room seats.</summary>
public sealed record Capacity
{
    private Capacity(int seats) => Seats = seats;

    public int Seats { get; }

    public static Result<Capacity> Create(int seats) =>
        seats < 0 ? new CapacityIsNegative(seats) : new Capacity(seats);
}
