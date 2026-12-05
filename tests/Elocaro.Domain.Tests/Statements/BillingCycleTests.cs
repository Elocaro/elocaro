using Elocaro.Domain.Common;
using Elocaro.Domain.Statements;

namespace Elocaro.Domain.Tests.Statements;

public class BillingCycleTests
{
    private static Period Range(int fromYear, int fromMonth, int toYear, int toMonth) =>
        new(new DateOnly(fromYear, fromMonth, 1), new DateOnly(toYear, toMonth, DateTime.DaysInMonth(toYear, toMonth)));

    [Fact]
    public void Without_a_statement_and_after_calendar_years_the_cycle_is_the_calendar_year()
    {
        Assert.Equal(Period.CalendarYear(2025), BillingCycle.EndingIn([], 2025));
        Assert.Equal(Period.CalendarYear(2025), BillingCycle.EndingIn([Period.CalendarYear(2026)], 2025));
        Assert.Equal(Period.CalendarYear(2025), BillingCycle.EndingIn([Range(2024, 3, 2024, 12)], 2025));
    }

    [Fact]
    public void Otherwise_the_periods_follow_the_latest_statement()
    {
        Period[] released = [Period.CalendarYear(2023), Range(2024, 7, 2025, 6)];
        Assert.Equal(Range(2025, 7, 2026, 6), BillingCycle.EndingIn(released, 2026));
        Assert.Equal(Range(2023, 7, 2024, 6), BillingCycle.EndingIn(released, 2024));
        Assert.True(BillingCycle.IsBilled(released, BillingCycle.EndingIn(released, 2024)));
        Assert.False(BillingCycle.IsBilled(released, BillingCycle.EndingIn(released, 2026)));
    }

    [Fact]
    public void A_cycle_starting_on_the_first_of_march_covers_leap_days()
    {
        Period[] released = [new(new DateOnly(2026, 3, 1), new DateOnly(2027, 2, 28))];
        Assert.Equal(new Period(new DateOnly(2027, 3, 1), new DateOnly(2028, 2, 29)), BillingCycle.EndingIn(released, 2028));
    }

    [Fact]
    public void The_next_due_period_is_last_years_one_or_the_one_after_the_latest_statement()
    {
        var today = new DateOnly(2027, 2, 1);
        Assert.Equal(Period.CalendarYear(2026), BillingCycle.NextDue([], today));
        Assert.Equal(Period.CalendarYear(2026), BillingCycle.NextDue([Period.CalendarYear(2025)], today));
        Assert.Equal(Period.CalendarYear(2027), BillingCycle.NextDue([Period.CalendarYear(2026)], today));
        Assert.Equal(Range(2026, 7, 2027, 6), BillingCycle.NextDue([Range(2025, 7, 2026, 6)], today));
    }

    [Fact]
    public void The_label_is_the_year_or_both_dates()
    {
        Assert.Equal("2026", BillingCycle.Label(Period.CalendarYear(2026)));
        Assert.Equal("01.07.2025–30.06.2026", BillingCycle.Label(Range(2025, 7, 2026, 6)));
    }
}
