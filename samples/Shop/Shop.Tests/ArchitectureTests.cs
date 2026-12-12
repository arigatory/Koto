using Koto.Testing.Architecture;
using Koto.Testing.Catalog;
using Shop.Api.Endpoints;
using Shop.Application.Orders;
using Shop.Domain.Orders;

namespace Shop.Tests;

/// <summary>One-line tests keep the structure of the service honest and its map current.</summary>
public class ArchitectureTests
{
    #region snippet:architecture
    [Fact]
    public void The_domain_depends_on_nothing_but_Koto_Domain() =>
        Layers.DomainShouldBePure(typeof(Order).Assembly);

    [Fact]
    public void The_use_cases_know_no_infrastructure() =>
        Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);

    [Fact]
    public void Every_error_has_a_valid_and_unique_code() =>
        ErrorCatalog.ShouldBeValid(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);
    #endregion

    #region snippet:domain-map
    [Fact]
    public void The_domain_map_is_up_to_date() =>
        DomainMap.ShouldBeUpToDate("../docs/domain-map.md",
            [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly, typeof(ApplyPromoCodeEndpoint).Assembly]);
    #endregion

    #region snippet:behaviour-checks
    [Fact]
    public void The_domain_takes_the_time_as_a_parameter() =>
        Layers.DomainShouldNotReadTheClock(typeof(Order).Assembly);

    [Fact]
    public void Every_error_is_named_by_a_test() =>
        ErrorCatalog.ShouldBeCovered(typeof(ArchitectureTests).Assembly, typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

    [Fact]
    public void Every_error_reaches_clients_in_its_fullest_form() =>
        ErrorCatalog.EnrichmentShouldBeComplete(typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly);

    [Fact]
    public void No_result_looks_like_the_envelope() =>
        ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(PlaceOrderHandler).Assembly);
    #endregion
}
