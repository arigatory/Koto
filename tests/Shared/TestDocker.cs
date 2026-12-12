namespace Koto.Tests.Shared;

/// <summary>
/// The fast run (<c>scripts/test-fast.sh</c>) excludes the tests marked <c>[Trait("Category", "Integration")]</c> and
/// sets <c>KOTO_TESTS_WITHOUT_DOCKER=1</c>. A test that starts a container without the mark fails here at once with
/// the fix, instead of making the fast run slow.
/// </summary>
internal static class TestDocker
{
    public static void Required(string what)
    {
        if (Environment.GetEnvironmentVariable("KOTO_TESTS_WITHOUT_DOCKER") == "1")
            throw new InvalidOperationException(
                $"{what} needs Docker, but this run excludes integration tests. " +
                "Mark the test class [Trait(\"Category\", \"Integration\")].");
    }
}
