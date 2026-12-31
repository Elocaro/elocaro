namespace Elocaro.Domain.Statements;

/// <summary>Proposal for the new monthly prepayment after a statement: annual costs ÷ 12 plus a safety margin, rounded up to whole euros.</summary>
public static class PrepaymentCalculator
{
    public const decimal DefaultSafetyPercent = 5m;

    private const int DaysOfYear = 365;

    /// <param name="share">Costs of the tenant in the billing period.</param>
    /// <param name="tenantDays">Days of the tenancy in the period (a part of the year is extrapolated to twelve months).</param>
    /// <param name="periodDays">Days of the billing period; a period shorter than a year is extrapolated to 365 days.</param>
    public static decimal Propose(decimal share, int tenantDays, int periodDays, decimal safetyPercent)
    {
        if (tenantDays <= 0 || periodDays <= 0)
        {
            return 0m;
        }

        // One division at the end: a repeating decimal in between would lift an exact amount to the next euro.
        var monthly = share * Math.Max(periodDays, DaysOfYear) * (100m + Math.Max(0m, safetyPercent)) / (tenantDays * 12m * 100m);
        return Math.Max(0m, Math.Ceiling(monthly));
    }

    /// <summary>First day of the month after the next one: the declaration should arrive before the change takes effect.</summary>
    public static DateOnly DefaultEffectiveDate(DateOnly sentOn) => new DateOnly(sentOn.Year, sentOn.Month, 1).AddMonths(2);
}
