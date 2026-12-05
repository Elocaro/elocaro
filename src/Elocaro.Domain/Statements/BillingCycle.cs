using System.Globalization;
using Elocaro.Domain.Common;

namespace Elocaro.Domain.Statements;

/// <summary>
/// The billing periods of a property: calendar years as long as nothing else was billed, otherwise twelve months that connect without a gap to the
/// latest released statement (e.g. a heating year from 1 July to 30 June).
/// </summary>
public static class BillingCycle
{
    /// <summary>The period of the cycle that ends in <paramref name="year"/>.</summary>
    public static Period EndingIn(IReadOnlyCollection<Period> released, int year)
    {
        ArgumentNullException.ThrowIfNull(released);
        if (released.Max(p => p.To) is not { } latest)
        {
            return Period.CalendarYear(year);
        }

        var next = latest.AddDays(1);
        var start = next.AddYears(year - next.Year);
        if (start.AddYears(1).AddDays(-1).Year > year)
        {
            start = start.AddYears(-1);
        }

        return new Period(start, start.AddYears(1).AddDays(-1));
    }

    /// <summary>The oldest period due for a statement: the one that ended last year, or the one after the latest released statement.</summary>
    public static Period NextDue(IReadOnlyCollection<Period> released, DateOnly today)
    {
        var period = EndingIn(released, today.Year - 1);
        return released.Max(p => p.To) is { } latest && latest >= period.To ? EndingIn(released, latest.Year + 1) : period;
    }

    /// <summary>Whether the period is (at least partly) covered by a released statement.</summary>
    public static bool IsBilled(IReadOnlyCollection<Period> released, Period period)
    {
        ArgumentNullException.ThrowIfNull(released);
        return released.Any(r => r.Overlaps(period));
    }

    public static bool IsCalendarYear(Period period) => period.To is { } to && period == Period.CalendarYear(to.Year);

    /// <summary>"2026" for a calendar year, otherwise the two dates.</summary>
    public static string Label(Period period) => IsCalendarYear(period)
        ? period.From.Year.ToString(CultureInfo.InvariantCulture)
        : string.Create(CultureInfo.InvariantCulture, $"{period.From:dd.MM.yyyy}–{period.To:dd.MM.yyyy}");
}
