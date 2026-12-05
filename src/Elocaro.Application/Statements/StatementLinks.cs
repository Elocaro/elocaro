using System.Globalization;
using Elocaro.Domain.Common;
using Elocaro.Domain.Statements;

namespace Elocaro.Application.Statements;

/// <summary>Addresses of the statement pages for a billing period: <c>jahr</c> for a calendar year, otherwise <c>von</c> and <c>bis</c>.</summary>
public static class StatementLinks
{
    public static string PeriodQuery(Period period) => BillingCycle.IsCalendarYear(period)
        ? string.Create(CultureInfo.InvariantCulture, $"jahr={period.From.Year}")
        : string.Create(CultureInfo.InvariantCulture, $"von={period.From:yyyy-MM-dd}&bis={period.To:yyyy-MM-dd}");

    public static string Wizard(Guid propertyId, Period period) => $"/verwaltung/objekte/{propertyId}/abrechnung?{PeriodQuery(period)}";
}
