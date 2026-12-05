using Elocaro.Application.OperatingCosts;
using Elocaro.Domain.Metering;
using Elocaro.Domain.OperatingCosts;
using Elocaro.Web.Display;

namespace Elocaro.Web.Components.Pages.Admin.OperatingCosts;

/// <summary>Texts of an allocation key in the table of the cost key page.</summary>
internal static class CostKeyText
{
    public static string Key(CostRuleView rule) => rule.Key switch
    {
        AllocationKey.Consumption => $"Verbrauch ({Labels.From(rule.MeterType ?? MeterType.ColdWater)})",
        AllocationKey.FixedPercent => "Fester Prozentsatz: " + string.Join(", ", rule.Shares.Select(a => $"{a.UnitName} {Format.Number(a.Percent)} %")),
        _ => Labels.From(rule.Key),
    };

    public static string PreDeduction(CostRuleView rule) =>
        rule.PreDeductionPercent is { } percent ? $"{Format.Number(percent)} %{Note(rule)}"
        : rule.PreDeductionAmount is { } amount ? $"{Format.Money(amount)} / Jahr{Note(rule)}"
        : "";

    private static string Note(CostRuleView rule) => rule.PreDeductionNote is { } note ? $" ({note})" : "";
}
