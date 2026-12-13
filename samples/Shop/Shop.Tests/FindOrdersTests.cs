using AwesomeAssertions;
using Shop.Application.Orders;

namespace Shop.Tests;

/// <summary>
/// Paging is the request's own rule: it never reaches the domain, so a validator checks it. The property is compared
/// without its case: once a host has started in the test process (the endpoint tests start one), FastEndpoints makes
/// FluentValidation spell property names as the JSON does, <c>pageSize</c>.
/// </summary>
public class FindOrdersTests
{
    private readonly FindOrdersValidator _validator = new();

    [Theory]
    [InlineData(1, 1)]
    [InlineData(7, 20)]
    [InlineData(1, FindOrdersValidator.MaxPageSize)]
    public void A_page_from_1_and_a_size_from_1_to_100_are_accepted(int page, int pageSize) =>
        _validator.Validate(new FindOrdersQuery(null, page, pageSize)).IsValid.Should().BeTrue();

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Pages_start_at_1(int page) =>
        _validator.Validate(new FindOrdersQuery(null, page, 20)).Errors.Should().ContainSingle()
            .Which.PropertyName.Should().BeEquivalentTo(nameof(FindOrdersQuery.Page));

    [Theory]
    [InlineData(0)]
    [InlineData(FindOrdersValidator.MaxPageSize + 1)]
    public void A_page_holds_1_to_100_orders(int pageSize) =>
        _validator.Validate(new FindOrdersQuery(null, 1, pageSize)).Errors.Should().ContainSingle()
            .Which.PropertyName.Should().BeEquivalentTo(nameof(FindOrdersQuery.PageSize));
}
