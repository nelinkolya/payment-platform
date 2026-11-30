using Payment.Domain;

namespace Payment.UnitTests.Domain;

public sealed class MoneyTests
{
    [Theory]
    [InlineData("0.01")]
    [InlineData("300")]
    [InlineData("1000.5")]
    [InlineData("-42.10")]
    public void FromDecimal_accepts_amounts_with_at_most_two_decimal_places(string input)
    {
        var amount = decimal.Parse(input, System.Globalization.CultureInfo.InvariantCulture);

        var money = Money.FromDecimal(amount);

        Assert.Equal(amount, money.Amount);
    }

    [Theory]
    [InlineData("0.001")]
    [InlineData("10.005")]
    [InlineData("-0.009")]
    [InlineData("300.500")]
    public void FromDecimal_rejects_more_than_two_decimal_places_instead_of_rounding(string input)
    {
        var amount = decimal.Parse(input, System.Globalization.CultureInfo.InvariantCulture);

        Assert.False(Money.TryFromDecimal(amount, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => Money.FromDecimal(amount));
    }

    [Fact]
    public void FromDecimal_rejects_amounts_that_do_not_fit_decimal_19_2()
    {
        Assert.False(Money.TryFromDecimal(Money.MaxAbsoluteAmount + 0.01m, out _));
        Assert.True(Money.TryFromDecimal(Money.MaxAbsoluteAmount, out _));
    }

    [Fact]
    public void Equal_amounts_with_different_decimal_scale_are_equal_and_print_identically()
    {
        var a = Money.FromDecimal(10.1m);
        var b = Money.FromDecimal(10.10m);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal("10.10 USD", a.ToString());
        Assert.Equal(a.ToString(), b.ToString());
    }

    [Fact]
    public void Arithmetic_is_exact()
    {
        var outstanding = Money.FromDecimal(1000m);
        var payment = Money.FromDecimal(300m);

        var remaining = outstanding - payment - payment - payment;

        Assert.Equal(Money.FromDecimal(100m), remaining);
        Assert.Equal(Money.FromDecimal(0.3m), Money.FromDecimal(0.1m) + Money.FromDecimal(0.2m));
    }

    [Fact]
    public void Comparison_and_sign_helpers()
    {
        var small = Money.FromDecimal(0.01m);
        var large = Money.FromDecimal(300m);

        Assert.True(small < large);
        Assert.True(large >= small);
        Assert.True(small.IsPositive);
        Assert.True((small - large).IsNegative);
        Assert.False(Money.Zero.IsPositive);
        Assert.False(Money.Zero.IsNegative);
        Assert.Equal(-1, small.CompareTo(large));
    }

    [Fact]
    public void ToString_is_culture_invariant()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("uk-UA");

            Assert.Equal("1234.50 USD", Money.FromDecimal(1234.5m).ToString());
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }
}
