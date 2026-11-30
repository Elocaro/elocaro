using Elocaro.Web.Prospects;

namespace Elocaro.Web.Tests;

public class ExposeFormTests
{
    [Theory]
    [InlineData("1.250", 1250)]
    [InlineData("1.250,50", 1250.5)]
    [InlineData("1250,5", 1250.5)]
    [InlineData("850.50", 850.5)]
    [InlineData("-12,30", -12.3)]
    public void Amounts_are_read_in_german_notation(string text, double expected) =>
        Assert.Equal(Dec.From(expected), ExposeEndpoint.ExposeForm.Money(text));

    [Fact]
    public void Unreadable_amounts_are_reported_instead_of_dropped()
    {
        Assert.Null(ExposeEndpoint.ExposeForm.Money("abc"));
        Assert.Null(ExposeEndpoint.ExposeForm.MoneyError(name => name == "miete" ? "1.250,00" : ""));

        var error = ExposeEndpoint.ExposeForm.MoneyError(name => name == "kaution" ? "zwei Monate" : null);

        Assert.Contains("Kaution", error, StringComparison.Ordinal);
        Assert.Contains("zwei Monate", error, StringComparison.Ordinal);
    }
}
