using Elocaro.Domain.Leases;
using Elocaro.Web.Display;
using Microsoft.Extensions.Localization;

namespace Elocaro.Web.Localization;

/// <summary>
/// Texts of the tenant portal. The key of a text is the German text itself, so German needs no entries; the translations are in
/// <c>PortalTexts.en.resx</c>. Dates and amounts keep the German format in every language.
/// </summary>
public sealed class PortalTexts;

public static class PortalTextExtensions
{
    public static string LeaseStatus(this IStringLocalizer<PortalTexts> texts, LeaseStatus status, DateOnly? end) =>
        status == Elocaro.Domain.Leases.LeaseStatus.Terminated
            ? end is { } day ? texts["endet am {0}", Format.Date(day)] : texts["läuft aus"]
            : texts[Labels.From(status)];

    public static string StatementResult(this IStringLocalizer<PortalTexts> texts, decimal balance) =>
        balance == 0m ? texts["Ausgeglichen"] : texts[balance > 0m ? "{0} Nachzahlung" : "{0} Guthaben", Format.Money(Math.Abs(balance))];
}
