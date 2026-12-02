using Elocaro.Domain.Common;
using Elocaro.Domain.Heating;

namespace Elocaro.Domain.Tests.Heating;

public class HeatingSettingsStatesTests
{
    private static readonly Guid Property = Guid.NewGuid();

    [Fact]
    public void The_state_with_the_latest_start_before_the_period_applies()
    {
        var since = new HeatingSettings(Property) { ConsumptionPercent = 50m };
        var from2026 = new HeatingSettings(Property, new DateOnly(2026, 1, 1)) { ConsumptionPercent = 60m };
        var from2028 = new HeatingSettings(Property, new DateOnly(2028, 1, 1)) { ConsumptionPercent = 70m };
        HeatingSettings[] states = [from2028, since, from2026];

        Assert.Equal(50m, HeatingSettings.For(states, Period.CalendarYear(2025))!.ConsumptionPercent);
        Assert.Equal(60m, HeatingSettings.For(states, Period.CalendarYear(2026))!.ConsumptionPercent);
        Assert.Equal(60m, HeatingSettings.For(states, Period.CalendarYear(2027))!.ConsumptionPercent);
        Assert.Equal(70m, HeatingSettings.For(states, Period.CalendarYear(2030))!.ConsumptionPercent);
    }

    [Fact]
    public void Before_the_first_state_the_earliest_applies_and_without_states_there_is_none()
    {
        var first = new HeatingSettings(Property, new DateOnly(2026, 1, 1)) { ConsumptionPercent = 60m };

        Assert.Equal(60m, HeatingSettings.For([first], Period.CalendarYear(2024))!.ConsumptionPercent);
        Assert.Null(HeatingSettings.For([], Period.CalendarYear(2024)));
    }
}
