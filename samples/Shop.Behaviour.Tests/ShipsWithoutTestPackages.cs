using AwesomeAssertions;

namespace Shop.Behaviour.Tests;

/// <summary>The service a newcomer copies runs without test packages (rereview-core Н11).</summary>
public class ShipsWithoutTestPackages
{
    [Fact]
    public void The_shop_references_no_test_package() =>
        typeof(Shop.Api.Endpoints.PlaceOrderEndpoint).Assembly.GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .Should().NotContain(name => name!.StartsWith("Koto.Testing", StringComparison.Ordinal) || name.Contains("Assertions", StringComparison.Ordinal));
}
