using Koto.Domain;

namespace Bonus.Domain.Accounts;

/// <summary>A number of points that moves: always more than zero.</summary>
public sealed record Points
{
    private Points(int count) => Count = count;

    public int Count { get; }

    public static Result<Points> Create(int count)
    {
        if (count <= 0) return new PointsMustBePositive(count);

        return new Points(count);
    }
}
