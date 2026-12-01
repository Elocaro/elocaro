using Elocaro.Application.Tax;
using Elocaro.Web.Components.Controls;
using Elocaro.Web.Display;

namespace Elocaro.Web.Components.Pages.Admin.Tax;

/// <summary>Chart data of the loan page.</summary>
internal static class LoanCharts
{
    public static List<ChartPoint> BalancePoints(LoanDetail detail) => [.. detail.Years.Select(y => new ChartPoint(
        y.Year.ToString(System.Globalization.CultureInfo.InvariantCulture),
        y.ClosingBalance,
        detail.Input.FixedUntil?.Year == y.Year ? "Zinsbindung endet" : null))];

    public static List<ChartSegment> SplitSegments(LoanDetail detail)
    {
        var interest = detail.Years.Sum(y => y.CertificateInterest ?? y.PlanInterest);
        var repayment = detail.Years.Sum(y => y.Repayment);
        return
        [
            new("Zinsen", interest, Format.Money(interest), ChartTone.Tertiary),
            new("Tilgung", repayment, Format.Money(repayment), ChartTone.Primary),
        ];
    }
}
