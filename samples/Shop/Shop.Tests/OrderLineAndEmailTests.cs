using AwesomeAssertions;
using Koto.Testing.Assertions;
using Shop.Domain.Customers;
using Shop.Domain.Orders;

namespace Shop.Tests;

public class EmailTests
{
    [Fact]
    public void An_address_is_trimmed_and_lower_cased()
    {
        Email.Create("  Ann@Example.com ").Value.Address.Should().Be("ann@example.com");
    }

    [Fact]
    public void Two_spellings_of_one_address_are_the_same_email()
    {
        Email.Create("Ann@Example.com").Value.Should().Be(Email.Create("ann@example.com").Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void An_address_is_required(string? address)
    {
        Email.Create(address).Should().BeFailureWith<EmailIsRequired>();
    }

    [Fact]
    public void An_address_contains_an_at_sign()
    {
        Email.Create("ann.example.com").Should().BeFailureWith<EmailIsMalformed>();
    }

    [Fact]
    public void An_address_knows_its_domain()
    {
        Email.Create("Ann@Example.com").Value.Domain.Should().Be("example.com");
    }

    [Theory]
    [InlineData("kate@shop.example", true)]
    [InlineData("Kate@Shop.Example", true)]
    [InlineData("ann@example.com", false)]
    [InlineData("ann@notshop.example", false)]
    [InlineData("ann@shop.example.com", false)]
    public void An_address_on_the_shops_own_domain_belongs_to_staff(string address, bool belongsToStaff)
    {
        Email.Create(address).Value.BelongsToStaff.Should().Be(belongsToStaff);
    }
}

public class CustomerTests
{
    private static Email AddressOf(string address) => Email.Create(address).Value;

    [Fact]
    public void A_customer_registers_with_an_email()
    {
        var customer = Customer.Register(AddressOf("ann@example.com")).Value;

        customer.Email.Address.Should().Be("ann@example.com");
        customer.Should().HaveRaised<CustomerRegisteredDomainEvent>().Which.CustomerId.Should().Be(customer.Id);
    }

    [Fact]
    public void Staff_cannot_register_as_customers()
    {
        Customer.Register(AddressOf("kate@shop.example")).Should().BeFailureWith<StaffCannotRegisterAsCustomers>();
    }
}

public class OrderLineTests
{
    [Fact]
    public void A_line_needs_a_product()
    {
        OrderLine.Create(product: " ", quantity: 1).Should().BeFailureWith<ProductIsRequired>();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void A_quantity_is_at_least_one(int quantity)
    {
        OrderLine.Create("Green tea", quantity).Should().BeFailureWith<QuantityMustBePositive>()
            .Which.Quantity.Should().Be(quantity);
    }
}
