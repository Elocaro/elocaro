using Elocaro.Application.Bank;

namespace Elocaro.Web.Components.Pages.Admin.Bank;

/// <summary>What a part of a transaction is; decides which fields the form shows.</summary>
public enum AssignmentPartKind
{
    /// <summary>Rent or deposit of a tenant (outflow: paid out to the tenant).</summary>
    Tenant,

    /// <summary>Pays a recorded receipt.</summary>
    Receipt,

    /// <summary>New costs (income: refund as a credit note).</summary>
    Cost,

    Loan,

    /// <summary>Returned direct debit.</summary>
    Return,
}

/// <summary>
/// Form row of an assignment part; <see cref="Target"/> carries "L:&lt;lease&gt;", "C:&lt;charge&gt;" or "D:&lt;lease&gt;" (deposit).
/// </summary>
public sealed class AssignmentPartForm
{
    /// <summary>Choosing another kind clears its fields, so that nothing hidden travels along; amount and note stay.</summary>
    public AssignmentPartKind Kind
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            Target = null;
            ReceiptId = null;
            LoanId = null;
            LoanInterest = null;
            ReversedPaymentId = null;
            ReturnFee = null;
            ClearCosts();
        }
    }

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

    /// <summary>The prefilled part of a transaction: rent for an income; for an expense the recorded receipt if an open amount fits, otherwise new costs.</summary>
    public static AssignmentPartForm For(AssignmentOptions options, decimal amount)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new AssignmentPartForm
        {
            Kind = amount > 0 ? AssignmentPartKind.Tenant
                : options.Receipts.Any(r => r.Open == -amount) ? AssignmentPartKind.Receipt
                : AssignmentPartKind.Cost,
        };
    }

    /// <summary>The kinds that are possible for the transaction, without those that have nothing to choose from.</summary>
    public static IReadOnlyList<AssignmentPartKind> Kinds(AssignmentOptions options, bool income)
    {
        ArgumentNullException.ThrowIfNull(options);
        return income
            ? [AssignmentPartKind.Tenant, AssignmentPartKind.Cost]
            : Enum.GetValues<AssignmentPartKind>().Where(k => k switch
            {
                AssignmentPartKind.Receipt => options.Receipts.Count > 0,
                AssignmentPartKind.Loan => options.Loans.Count > 0,
                AssignmentPartKind.Return => options.ReversiblePayments.Count > 0,
                AssignmentPartKind.Tenant => options.Leases.Count > 0,
                _ => true,
            }).OrderBy(k => k == AssignmentPartKind.Tenant).ToList();
    }

    public static string KindText(AssignmentPartKind kind, bool income) => kind switch
    {
        AssignmentPartKind.Tenant => income ? "Miete oder Kaution" : "Auszahlung an Mieter",
        AssignmentPartKind.Receipt => "Erfasste Rechnung",
        AssignmentPartKind.Cost => income ? "Kostenerstattung" : "Neue Kosten",
        AssignmentPartKind.Loan => "Darlehensrate",
        _ => "Rücklastschrift",
    };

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

    /// <summary>All costs of the chosen receipt are booked already.</summary>
    public bool OnlyPayable(AssignmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ReceiptId is not null && options.Receipts.Any(r => r.Id == ReceiptId && r.FullyAllocated);
    }

    /// <summary>A receipt whose costs are booked can only be paid: cost fields filled in before must not travel along.</summary>
    public void ReceiptChosen(AssignmentOptions options)
    {
        if (OnlyPayable(options))
        {
            ClearCosts();
        }
    }

    private void ClearCosts()
    {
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

    /// <summary>What is still missing for the chosen kind (the service checks again); <c>null</c> if complete.</summary>
    public string? Missing()
    {
        var hasCostType = !string.IsNullOrWhiteSpace(CostType);
        return Kind switch
        {
            AssignmentPartKind.Tenant => string.IsNullOrEmpty(Target) ? "Bitte das Mietverhältnis, die Forderung oder die Kaution wählen." : null,
            AssignmentPartKind.Return => ReversedPaymentId is null ? "Bitte die stornierte Zahlung wählen." : null,
            AssignmentPartKind.Loan => LoanId is null ? "Bitte das Darlehen wählen." : null,
            AssignmentPartKind.Receipt when ReceiptId is null => "Bitte den Beleg wählen.",
            AssignmentPartKind.Receipt => hasCostType != (PropertyId is not null) ? "Bitte Kostenart und Objekt angeben oder beides leer lassen." : null,
            _ => hasCostType && PropertyId is not null ? null : "Bitte Kostenart und Objekt wählen.",
        };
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
            CostType = string.IsNullOrWhiteSpace(CostType) ? null : CostType,
            PropertyId = PropertyId,
            UnitId = UnitId,
            From = From,
            To = To,
            Allocable = Allocable,
            ReceiptId = ReceiptId,
            LoanId = LoanId,
            LoanInterest = LoanInterest,
            ReversedPaymentId = ReversedPaymentId,
            ReturnFee = ReturnFee,
            Note = string.IsNullOrWhiteSpace(Note) ? null : Note.Trim(),
        };
    }
}
