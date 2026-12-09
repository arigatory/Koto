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

    // `Email? email` and `Email email` are different contracts: an optional value must stay visible in the map.
    [Fact]
    public void Keeps_nullable_reference_and_value_types_nullable()
    {
        Map.Should().Contain("- `ChangeNote(string? note, int? priority)` → `void`");
        Map.Should().Contain("- `Tags(OrderId? after)` → `IReadOnlyList<string?>`");
        Map.Should().Contain("- `OrderNoteChanged(OrderId OrderId, string? Note, int? Priority)`");
    }

    [Fact]
    public void Lists_the_error_catalog_with_codes_and_detail_types()
    {
        Map.Should().Contain("## Errors");
        Map.Should().Contain("| `orders.order.already-cancelled` | 409 | `OrderAlreadyCancelled` | `orderId`: Guid |");
        Map.Should().Contain("| `wallet.account.insufficient-funds` | 422 | `InsufficientFunds` | `available`: int, `requested`: int |");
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
    public void A_path_is_resolved_next_to_the_test_file_even_when_the_build_mapped_source_paths()
    {
        // ContinuousIntegrationBuild=true compiles "/_/tests/…/DomainMapTests.cs" into [CallerFilePath].
        const string mapped = "/_/tests/Koto.Testing.Tests/DomainMapTests.cs";
        var relative = $"obj/domain-map-tests/{Guid.NewGuid():N}.md";
        var expectedFile = Path.Combine(TestProjectDirectory(), relative);
        try
        {
            var run = () => DomainMap.ShouldBeUpToDate(relative, [typeof(Order).Assembly], mapped);

            run.Should().Throw<InvalidOperationException>().WithMessage("*missing*");
            File.Exists(expectedFile).Should().BeTrue();
        }
        finally
        {
            File.Delete(expectedFile);
        }
    }

    [Fact]
    public void A_test_file_that_cannot_be_found_is_reported_instead_of_writing_somewhere_else()
    {
        var run = () => DomainMap.ShouldBeUpToDate("map.md", [typeof(Order).Assembly], "/_/nowhere/NoSuchTests.cs");

        run.Should().Throw<InvalidOperationException>().WithMessage("*NoSuchTests.cs*absolute path*");
    }

    private static string TestProjectDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Koto.Testing.Tests.csproj")))
            directory = directory.Parent;
        return directory!.FullName;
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
