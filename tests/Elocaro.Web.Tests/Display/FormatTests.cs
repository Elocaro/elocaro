using Elocaro.Web.Display;

namespace Elocaro.Web.Tests.Display;

public class FormatTests
{
    [Theory]
    [InlineData(5.5, "5,5 %")]
    [InlineData(100, "100 %")]
    [InlineData(3.456, "3,46 %")]
    [InlineData(0, "0 %")]
    public void Percent_uses_the_German_decimal_comma_and_at_most_two_decimals(double value, string expected) =>
        Assert.Equal(expected, Format.Percent((decimal)value));

    [Fact]
    public void Percent_of_an_unknown_value_is_a_dash() => Assert.Equal("–", Format.Percent(null));

    [Theory]
    [InlineData(0.123456, 6, "0,123456")]
    [InlineData(0.1, 6, "0,1")]
    [InlineData(1234.5, 3, "1.234,5")]
    public void Places_shows_up_to_the_given_decimals_without_trailing_zeros(double value, int decimals, string expected) =>
        Assert.Equal(expected, Format.Places((decimal)value, decimals));

    [Fact]
    public void Area_has_at_most_two_decimals_and_the_unit() => Assert.Equal("62,5 m²", Format.Area(62.5m));
}
