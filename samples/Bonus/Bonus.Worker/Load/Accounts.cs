namespace Bonus.Worker.Load;

public static class TestAccounts
{
    public const int Count = 20;
    public const int WelcomePoints = 1000;

    public static Guid Id(int n) => new($"00000000-0000-0000-0000-{n + 1:D12}");
}
