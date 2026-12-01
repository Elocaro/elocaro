using Elocaro.Application.Statements;
using Elocaro.Domain.Statements;
using Elocaro.Web.Components.Controls;
using Elocaro.Web.Display;

namespace Elocaro.Web.Components.Pages.Admin.OperatingCosts;

/// <summary>Choices of the dispatch form on the statement page.</summary>
public sealed class DispatchSendForm
{
    public DispatchChannel Channel { get; set; }

    public bool ProposePrepayments { get; set; } = true;

    public decimal? SafetyPercent { get; set; }

    public DateOnly? PrepaymentFrom { get; set; }
}

/// <summary>What the statement page derives from the dispatch overview without a browser.</summary>
public static class StatementDetailsView
{
    /// <summary>The track "Freigegeben → Versendet → Zugang bestätigt → Vorauszahlungen geprüft".</summary>
    public static List<ProcessStep> DispatchSteps(DispatchOverview overview)
    {
        ArgumentNullException.ThrowIfNull(overview);
        var tenancies = overview.Tenancies;
        var sent = tenancies.Count(t => t.Dispatch is not null);
        var delivered = tenancies.Count(t => t.Dispatch is { ReceivedOn: not null });
        var proposals = tenancies.Where(t => t.Dispatch is not null).SelectMany(t => t.Dispatch!.Proposals).ToList();
        var allSent = tenancies.Count > 0 && sent == tenancies.Count;
        var allDelivered = tenancies.Count > 0 && delivered == tenancies.Count;
        return
        [
            new("Freigegeben", ProcessState.Done, Format.Day(overview.Statement.Summary.ReleasedAt)),
            new("Versendet", allSent ? ProcessState.Done : ProcessState.Current, $"{sent} von {tenancies.Count}"),
            new("Zugang bestätigt", allDelivered ? ProcessState.Done : allSent ? ProcessState.Current : ProcessState.Open, $"{delivered} von {tenancies.Count}"),
            new("Vorauszahlungen geprüft", proposals.Count == 0 ? ProcessState.Unknown : proposals.All(p => p.Status != ProposalStatus.Open) ? ProcessState.Done : allDelivered ? ProcessState.Current : ProcessState.Open),
            new("Belege für Mieter", ProcessState.Unknown, "freiwillig"),
        ];
    }
}
