using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

public class ValueObjectTests
{
    [Fact]
    public void Value_objects_with_the_same_values_are_equal()
    {
        Assert.Equal(new Money(10m, "usd"), new Money(10m, "USD"));
        Assert.Equal(new PriceRange(new Money(1m, "EUR"), new Money(2m, "EUR")),
            new PriceRange(new Money(1m, "EUR"), new Money(2m, "EUR")));
    }

    [Fact]
    public void Value_objects_with_different_values_are_not_equal()
    {
        Assert.NotEqual(new Money(10m, "USD"), new Money(10m, "EUR"));
    }

    [Fact]
    public void Invalid_values_cannot_be_constructed()
    {
        Assert.Throws<ArgumentException>(() => new Money(1m, "dollars"));
    }
}
