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
    public void An_address_is_at_most_150_characters_long()
    {
        var tooLong = new string('a', 150) + "@example.com";

        Email.Create(tooLong).Should().BeFailureWith<EmailIsTooLong>().Which.MaxLength.Should().Be(150);
    }

    [Fact]
    public void An_address_contains_an_at_sign()
    {
        Email.Create("ann.example.com").Should().BeFailureWith<EmailIsMalformed>();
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
