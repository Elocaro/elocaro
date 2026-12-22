using Elocaro.Application.Bank;
using Elocaro.Domain.Receipts;

namespace Elocaro.Web.Components.Pages.Admin.Bank;

/// <summary>
/// Form row of an assignment part; <see cref="Target"/> carries "L:&lt;lease&gt;", "C:&lt;charge&gt;" or "D:&lt;lease&gt;" (deposit).
/// </summary>
public sealed class AssignmentPartForm
{
    public decimal? Amount { get; set; }

    public string? Target { get; set; }

    public string? CostType { get; set; }

    public Guid? PropertyId { get; set; }

    public Guid? UnitId { get; set; }

    public DateOnly? From { get; set; }

    public DateOnly? To { get; set; }

    /// <summary><c>null</c> = according to the cost type.</summary>
    public bool? Allocable { get; set; }

    public Guid? ReceiptId { get; set; }

    public Guid? LoanId { get; set; }

    /// <summary>Interest share of a loan instalment; <c>null</c> = according to the repayment plan.</summary>
    public decimal? LoanInterest { get; set; }

    /// <summary>Returned direct debit: the payment this booking takes back.</summary>
    public Guid? ReversedPaymentId { get; set; }

    /// <summary>Returned direct debit: fee charged to the tenant; <c>null</c> = the excess of the returned amount.</summary>
    public decimal? ReturnFee { get; set; }

    public string? Note { get; set; }

    /// <summary>The selectable targets: leases, for income also open charges, and the deposits (for a payout only if something is held).</summary>
    public static IReadOnlyList<string> TargetKeys(AssignmentOptions options, bool income)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Leases.Select(l => $"L:{l.Id}")
            .Concat(income ? options.Charges.Select(c => $"C:{c.Id}") : [])
            .Concat(options.Deposits.Where(d => income || d.Held > 0).Select(d => $"D:{d.LeaseId}"))
            .ToList();
    }

    public static string TargetText(AssignmentOptions options, string? key)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (key is null)
        {
            return "";
        }

        if (key.StartsWith("D:", StringComparison.Ordinal))
        {
            return options.Deposits.FirstOrDefault(d => $"D:{d.LeaseId}" == key)?.Text ?? "";
        }

        return key.StartsWith("L:", StringComparison.Ordinal)
            ? options.Leases.FirstOrDefault(l => $"L:{l.Id}" == key)?.Text ?? ""
            : "Forderung: " + (options.Charges.FirstOrDefault(c => $"C:{c.Id}" == key)?.Text ?? "");
    }

    /// <summary>The part only pays a recorded receipt, whose costs are booked already.</summary>
    public bool PaysReceipt => ReceiptId is not null && string.IsNullOrWhiteSpace(CostType) && PropertyId is null;

    /// <summary>All costs of the chosen receipt are booked already.</summary>
    public bool OnlyPayable(AssignmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ReceiptId is not null && options.Receipts.Any(r => r.Id == ReceiptId && r.FullyAllocated);
    }

    /// <summary>A receipt whose costs are booked can only be paid: cost fields filled in before must not travel along.</summary>
    public void ReceiptChosen(AssignmentOptions options)
    {
        if (!OnlyPayable(options))
        {
            return;
        }

        CostType = null;
        PropertyId = null;
        UnitId = null;
        From = null;
        To = null;
        Allocable = null;
    }

    public static string ReceiptText(AssignmentOptions options, Guid? id)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Receipts.FirstOrDefault(r => r.Id == id)?.Text ?? "";
    }

    /// <summary>Where the part goes, for the list of parts.</summary>
    public string Text(AssignmentOptions options, bool income)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrEmpty(Target))
        {
            return TargetText(options, Target);
        }

        var costs = string.Join(" · ", new[] { CostTypeText(CostType), options.Properties.FirstOrDefault(o => o.Id == PropertyId)?.Name }.Where(text => !string.IsNullOrEmpty(text)));
        if (income)
        {
            return string.IsNullOrWhiteSpace(CostType) ? "Nach Verrechnungsreihenfolge" : "Kostenerstattung (Gutschrift): " + costs;
        }

        if (ReversedPaymentId is { } reversed)
        {
            return "Rücklastschrift: " + (options.ReversiblePayments.FirstOrDefault(p => p.Id == reversed)?.Text ?? "");
        }

        if (LoanId is { } loan)
        {
            return "Darlehensrate: " + (options.Loans.FirstOrDefault(l => l.Id == loan)?.Text ?? "");
        }

        return PaysReceipt ? "Rechnung bezahlt: " + ReceiptText(options, ReceiptId) : costs;
    }

    private static string CostTypeText(string? key) =>
        CostTypes.All.FirstOrDefault(k => k.Key == key) is { } kind
            ? kind.Allocable ? $"{kind.BetrKvNumber}. {kind.Name}" : $"{kind.Name} (nicht umlagefähig)"
            : "";

    public AssignmentPartForm Copy() => (AssignmentPartForm)MemberwiseClone();

    /// <summary>Checks the required target of a part before it is added (the service checks again).</summary>
    public Application.Common.Result Validate(bool income)
    {
        if (ReversedPaymentId is not null || LoanId is not null || !string.IsNullOrEmpty(Target) || PaysReceipt || (!string.IsNullOrWhiteSpace(CostType) && PropertyId is not null))
        {
            return new Application.Common.Result(true, []);
        }

        return Application.Common.Result.Failed(income
            ? "Bitte ein Mietverhältnis oder eine Forderung wählen, oder für eine Kostenerstattung Kostenart und Objekt angeben."
            : "Bitte Kostenart und Objekt oder einen vorhandenen Beleg wählen, eine Rücklastschrift oder ein Darlehen zuordnen, oder einen Mieter für die Auszahlung wählen.");
    }

    public AssignmentPartInput ToInput()
    {
        Guid? lease = null;
        Guid? charge = null;
        Guid? deposit = null;
        if (Target is { Length: > 2 } && Guid.TryParse(Target.AsSpan(2), out var id))
        {
            if (Target.StartsWith("L:", StringComparison.Ordinal))
            {
                lease = id;
            }
            else if (Target.StartsWith("C:", StringComparison.Ordinal))
            {
                charge = id;
            }
            else if (Target.StartsWith("D:", StringComparison.Ordinal))
            {
                deposit = id;
            }
        }

        return new AssignmentPartInput
        {
            Amount = Amount,
            LeaseId = lease,
            ChargeId = charge,
            DepositLeaseId = deposit,
            // Cost fields filled in before the target was set to a deposit must not travel along.
            CostType = deposit is not null || string.IsNullOrWhiteSpace(CostType) ? null : CostType,
            PropertyId = deposit is null ? PropertyId : null,
            UnitId = deposit is null ? UnitId : null,
            From = deposit is null ? From : null,
            To = deposit is null ? To : null,
            Allocable = deposit is null ? Allocable : null,
            ReceiptId = deposit is null ? ReceiptId : null,
            LoanId = LoanId,
            LoanInterest = LoanId is null ? null : LoanInterest,
            ReversedPaymentId = ReversedPaymentId,
            ReturnFee = ReversedPaymentId is null ? null : ReturnFee,
            Note = string.IsNullOrWhiteSpace(Note) ? null : Note.Trim(),
        };
    }
}
