using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Elocaro.Application.Heating;
using Elocaro.Application.OperatingCosts;
using Elocaro.Application.Statements;
using Elocaro.Domain.Common;
using Elocaro.Domain.Statements;
using Elocaro.Web.Components.Common;
using Elocaro.Web.Display;

namespace Elocaro.Web.Components.Pages.Admin.OperatingCosts;

/// <summary>One line of the setup list of the statement wizard (what the statement relies on besides receipts and meters).</summary>
public sealed record WizardSetupItem(string Title, string Status, StatusLevel Level, string Text, string Href);

/// <summary>One line of the cost checklist: this year against the previous one.</summary>
public sealed record WizardCostRow(string Name, decimal Current, decimal? Previous, string Change, string Status, bool Missing);

/// <summary>
/// The billing period as entered on the statement pages: <see cref="Period"/> is the last valid one, <see cref="Error"/> says what is wrong with
/// the dates entered since.
/// </summary>
public sealed class PeriodSelection
{
    public PeriodSelection(Period initial) => (Period, From, To) = (initial, initial.From, initial.To);

    public Period Period { get; private set; }

    public DateOnly? From { get; private set; }

    public DateOnly? To { get; private set; }

    public string? Error { get; private set; }

    /// <summary>The start of the page: <c>von</c> and <c>bis</c>, else the calendar year <c>jahr</c>, else <paramref name="fallback"/>.</summary>
    public static PeriodSelection Start(DateOnly? from, DateOnly? to, int? year, Period fallback)
    {
        var selection = new PeriodSelection(fallback);
        if (from is not null || to is not null)
        {
            selection.Set(from, to);
        }
        else if (year is { } value)
        {
            var valid = value is >= 1 and <= 9998;
            selection.Set(valid ? new DateOnly(value, 1, 1) : DateOnly.MinValue, valid ? new DateOnly(value, 12, 31) : DateOnly.MinValue);
        }

        return selection;
    }

    /// <summary>A new start proposes the end twelve months later. Returns whether there is a new valid period.</summary>
    public bool SetFrom(DateOnly? from) => Set(from, from is { Year: >= 2000 and <= 2100 } start ? start.AddYears(1).AddDays(-1) : To);

    public bool SetTo(DateOnly? to) => Set(From, to);

    private bool Set(DateOnly? from, DateOnly? to)
    {
        (From, To) = (from, to);
        Error = (from, to) switch
        {
            (null, _) or (_, null) => "Bitte Beginn und Ende des Abrechnungszeitraums angeben.",
            ({ Year: < 2000 or > 2100 }, _) or (_, { Year: < 2000 or > 2100 }) => "Bitte einen Zeitraum zwischen 2000 und 2100 angeben.",
            ({ } f, { } t) when t < f => "Das Ende des Abrechnungszeitraums liegt vor dem Beginn.",
            ({ } f, { } t) when t > f.AddYears(1).AddDays(-1) => "Der Abrechnungszeitraum darf höchstens 12 Monate umfassen (§ 556 Abs. 3 BGB).",
            _ => null,
        };
        if (Error is not null || new Period(from!.Value, to) == Period)
        {
            return false;
        }

        Period = new Period(from.Value, to);
        return true;
    }
}

/// <summary>Form of the last wizard step.</summary>
public sealed class ReleaseInput
{
    public bool Acknowledge { get; set; }

    [StringLength(2000)]
    public string? Note { get; set; }
}

/// <summary>What the statement wizard shows and derives from the prepared <see cref="StatementWizard"/> without a browser.</summary>
public static class StatementWizardView
{
    /// <summary>The six steps; findings that need attention show as a badge in the step list.</summary>
    public static IReadOnlyList<WizardStepInfo> StepsOf(StatementWizard wizard)
    {
        ArgumentNullException.ThrowIfNull(wizard);
        WizardStepInfo Step(WizardStep target, string title, string? description = null)
        {
            var count = wizard.Findings.Count(f => f.Step == target && f.Severity != FindingSeverity.Info);
            return new(title, Description: description, Badge: count > 0 ? count.ToString(CultureInfo.InvariantCulture) : null,
                BadgeLabel: count > 0 ? (count == 1 ? "1 Hinweis" : $"{count} Hinweise") : null);
        }

        var period = Format.Period(wizard.Preview.Result.BillingPeriod);
        return
        [
            Step(WizardStep.PeriodAndProperty, "Zeitraum und Objekt"),
            Step(WizardStep.Costs, "Checkliste Kosten", $"Erfasste Kostenarten {period} im Vergleich zum Vorjahr. Fehlende wiederkehrende Kostenarten sind markiert."),
            Step(WizardStep.Meters, "Zählerstände vollständig?"),
            Step(WizardStep.Occupancy, "Personen und Belegung prüfen"),
            Step(WizardStep.Calculation, "Berechnung und Vorschau"),
            Step(WizardStep.Release, "Freigabe"),
        ];
    }

    /// <summary>What the statement relies on besides receipts and meters: supply contracts, allocation keys, heating settings.</summary>
    public static IReadOnlyList<WizardSetupItem> SetupItems(Guid propertyId, SupplyOverview? supply, CostAllocationOverview? keys, HeatingSettingsView? heating)
    {
        var items = new List<WizardSetupItem>();
        var contracts = supply?.Contracts.Count ?? 0;
        items.Add(new("Versorgungsverträge", contracts > 0 ? $"{contracts} angelegt" : "keine", contracts > 0 ? StatusLevel.Success : StatusLevel.Neutral,
            contracts > 0 ? "Wasser, Strom oder Gas werden aus Zählerstand und Tarif berechnet." : "Nur nötig, wenn Kosten aus Verbrauch und Tarif entstehen; Rechnungen als Belege genügen sonst.",
            $"/verwaltung/objekte/{propertyId}/versorgung"));
        if (keys is not null)
        {
            var own = keys.Rows.Count(r => r.Current is not null);
            items.Add(new("Umlageschlüssel", own > 0 ? $"{own} festgelegt" : "Standard", own > 0 ? StatusLevel.Success : StatusLevel.Warning,
                own > 0 ? "Kostenarten ohne eigenen Schlüssel werden nach Wohnfläche umgelegt." : "Alle Kostenarten werden nach Wohnfläche umgelegt. Prüfen Sie, ob Ihr Mietvertrag etwas anderes vorsieht.",
                $"/verwaltung/objekte/{propertyId}/umlageschluessel"));
        }

        if (heating is not null)
        {
            items.Add(new("Heizkosten", heating.Saved ? "gespeichert" : "Standard", heating.Saved ? StatusLevel.Success : StatusLevel.Warning,
                heating.Saved ? "Energieträger und Verteilung sind bestätigt." : "Es gelten Standardwerte (70 % Verbrauch, Gas). Bestätigen Sie sie, bevor Sie die Heizkosten abrechnen.",
                $"/verwaltung/objekte/{propertyId}/heizung"));
        }

        return items;
    }

    /// <summary>Number of months of a billing period (at least one).</summary>
    public static decimal MonthsOf(Period period)
    {
        return Math.Max(1, (period.To!.Value.Year - period.From.Year) * 12 + period.To.Value.Month - period.From.Month + 1);
    }

    /// <summary>Cost types of this and the previous year side by side, with the change and a status ("ok", "neu", "prüfen", "fehlt").</summary>
    public static IEnumerable<WizardCostRow> CostRows(StatementWizard wizard)
    {
        ArgumentNullException.ThrowIfNull(wizard);
        var current = wizard.Preview.Result.CostTypes.ToDictionary(t => t.CostType);
        var previous = wizard.Previous?.CostTypes.ToDictionary(t => t.CostType) ?? [];
        foreach (var key in current.Keys.Union(previous.Keys).OrderBy(k => (current.GetValueOrDefault(k) ?? previous[k]).Name, StringComparer.CurrentCulture))
        {
            var now = current.GetValueOrDefault(key);
            var old = previous.GetValueOrDefault(key);
            var change = now is not null && old is { Total: > 0 } ? (now.Total - old.Total) / old.Total * 100m : (decimal?)null;
            var finding = wizard.Findings.Any(f => f.Step == WizardStep.Costs && f.CostType == key && f.Severity == FindingSeverity.Warning);
            yield return new WizardCostRow(
                (now ?? old)!.Name,
                now?.Total ?? 0m,
                old?.Total,
                change is { } value ? $"{(value > 0 ? "↑ +" : value < 0 ? "↓ " : "")}{value:0.#} %" : "–",
                now is null || now.Total == 0 ? "fehlt" : old is null ? "neu" : finding ? "prüfen" : "ok",
                (now is null || now.Total == 0) && old is { Total: > 0 });
        }
    }
}
