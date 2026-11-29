using AwesomeAssertions;
using Koto.Testing.Catalog;
using PureDomain.Orders;

namespace Koto.Testing.Tests;

public class DomainMapTests
{
    private static readonly string Map = DomainMap.Describe(typeof(Order).Assembly);

    [Fact]
    public void Lists_aggregates_with_their_operations_in_declaration_order()
    {
        Map.Should().Contain("## Aggregates");
        Map.Should().Contain("### Order");
        Map.Should().Contain("- `Place()` → `Order`");
        Map.Should().Contain("- `Cancel(string reason)` → `Result`");
        Map.IndexOf("`Place()`", StringComparison.Ordinal).Should().BeLessThan(Map.IndexOf("`Cancel(", StringComparison.Ordinal));
    }

    [Fact]
    public void Marks_event_sourced_aggregates()
    {
        var account = Map[Map.IndexOf("### Account", StringComparison.Ordinal)..];

        account.Should().StartWith("### Account\n\nEvent-sourced");
        account.Should().Contain("- `Withdraw(int amount)` → `Result`");
        account.Should().NotContain("Apply(");
    }

    [Fact]
    public void Lists_domain_events_with_their_data()
    {
        Map.Should().Contain("## Domain events");
        Map.Should().Contain("- `OrderCancelledDomainEvent(OrderId OrderId, string Reason)`");
        Map.Should().Contain("- `CoinsDeposited(int Amount)`");
    }

    [Fact]
    public void Lists_the_error_catalog_with_codes_and_detail_types()
    {
        Map.Should().Contain("## Errors");
        Map.Should().Contain("| `orders.order.already-cancelled` | `OrderAlreadyCancelled` | `orderId`: Guid |");
        Map.Should().Contain("| `wallet.account.insufficient-funds` | `InsufficientFunds` | `available`: int, `requested`: int |");
    }

    [Fact]
    public void Leaves_out_sections_that_have_nothing_to_show()
    {
        Map.Should().NotContain("## Commands").And.NotContain("## Queries").And.NotContain("## Value objects");
    }

    [Fact]
    public void Is_the_same_on_every_run()
    {
        DomainMap.Describe(typeof(Order).Assembly).Should().Be(Map);
    }

    [Fact]
    public void A_missing_map_is_written_and_the_test_fails_once()
    {
        var file = Path.Combine(Path.GetTempPath(), $"koto-domain-map-{Guid.NewGuid():N}", "domain-map.md");
        try
        {
            var firstRun = () => DomainMap.ShouldBeUpToDate(file, [typeof(Order).Assembly]);
            var secondRun = () => DomainMap.ShouldBeUpToDate(file, [typeof(Order).Assembly]);

            firstRun.Should().Throw<InvalidOperationException>().WithMessage("*missing*rewritten*");
            File.ReadAllText(file).Should().Be(Map);
            secondRun.Should().NotThrow();
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void A_stale_map_is_rewritten_and_the_test_fails_once()
    {
        var file = Path.Combine(Path.GetTempPath(), $"koto-domain-map-{Guid.NewGuid():N}", "domain-map.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "# Domain map\n\nAn order can be cancelled twice.\n");
        try
        {
            var run = () => DomainMap.ShouldBeUpToDate(file, [typeof(Order).Assembly]);

            run.Should().Throw<InvalidOperationException>().WithMessage("*out of date*");
            File.ReadAllText(file).Should().Be(Map);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }
}
