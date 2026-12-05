using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;

namespace Elocaro.Domain.Finance;

public enum ChargeType
{
    /// <summary>Monthly rent from the rent components (automatic).</summary>
    Rent = 0,
    AdditionalPayment = 1,

    /// <summary>Tenant credit, e.g. from the utility cost statement (negative amount).</summary>
    Refund = 2,
    DunningFee = 3,
    ReturnedDebitFee = 4,
    DefaultInterest = 5,
    Damages = 6,
    Deposit = 7,

    /// <summary>Outstanding amount from the period before accounting started.</summary>
    BalanceCarriedForward = 8,

    /// <summary>Credit for an acknowledged rent reduction, one per month (negative amount, automatic).</summary>
    RentReduction = 9,

    /// <summary>Credit that settles the open prepayments of a billing period when the statement is booked (only the result of the statement is owed).</summary>
    PrepaymentSettlement = 10,
    Miscellaneous = 99,
}

/// <summary>Rank for allocation under § 367 BGB.</summary>
public enum AllocationRank
{
    Costs = 0,
    Interest = 1,
    PrincipalClaim = 2,
}

/// <summary>
/// A claim against the tenant (debit) or, for a negative amount, a credit note (credit).
/// The job creates monthly rents per component and service month; everything else is created manually.
/// </summary>
public sealed class Charge : Entity
{
    private Charge()
    {
        Name = "";
    }

    public Charge(Guid leaseId, ChargeType kind, DateOnly due, decimal amount, string name)
    {
        if (kind is ChargeType.Rent or ChargeType.RentReduction or ChargeType.PrepaymentSettlement)
        {
            throw new ArgumentException("Monatsmieten, Mietminderungen und der Ausgleich von Vorauszahlungen entstehen über ihre eigenen Methoden.", nameof(kind));
        }

        LeaseId = leaseId;
        Kind = kind;
        Due = due;
        Amount = amount;
        Name = name;
        Validate();
    }

    public Guid LeaseId { get; private set; }

    public ChargeType Kind { get; private set; }

    /// <summary>Only for monthly rents: which component.</summary>
    public RentComponentType? Component { get; private set; }

    /// <summary>Only for monthly rents: first day of the month for which the rent is owed.</summary>
    public DateOnly? ServiceMonth { get; private set; }

    public DateOnly Due { get; private set; }

    public decimal Amount { get; private set; }

    public string Name { get; private set; }

    /// <summary>Only for the settlement of open prepayments: first day of the billing period.</summary>
    public DateOnly? PeriodFrom { get; private set; }

    /// <summary>Only for the settlement of open prepayments: last day of the billing period.</summary>
    public DateOnly? PeriodTo { get; private set; }

    /// <summary>Only for the settlement of open prepayments: the statement version that booked it.</summary>
    public Guid? StatementId { get; private set; }

    /// <summary>Only for the credit of a rent reduction: the reduction it belongs to.</summary>
    public Guid? ReductionId { get; private set; }

    public string? Note { get; set; }

    /// <summary>Monthly rent from the lease (also the basis of the cash-basis rule for regularly recurring rent).</summary>
    public bool Automatic => Kind == ChargeType.Rent;

    /// <summary>Created and adjusted by the job from the lease or a rent reduction: no manual correction or deletion.</summary>
    public bool Generated => Kind is ChargeType.Rent or ChargeType.RentReduction;

    public AllocationRank Rank => RankOf(Kind);

    /// <summary>Rank of a claim type under § 367 BGB: costs, interest, otherwise principal claim.</summary>
    public static AllocationRank RankOf(ChargeType kind) => kind switch
    {
        ChargeType.DunningFee or ChargeType.ReturnedDebitFee => AllocationRank.Costs,
        ChargeType.DefaultInterest => AllocationRank.Interest,
        _ => AllocationRank.PrincipalClaim,
    };

    public static Charge MonthlyRent(Guid leaseId, DateOnly serviceMonth, RentComponentType component, DateOnly due, decimal amount, string name)
    {
        if (serviceMonth.Day != 1)
        {
            throw new ArgumentException("Der Leistungsmonat beginnt am Ersten.", nameof(serviceMonth));
        }

        var charge = new Charge
        {
            LeaseId = leaseId,
            Kind = ChargeType.Rent,
            Component = component,
            ServiceMonth = serviceMonth,
            Due = due,
            Amount = amount,
            Name = name,
        };
        charge.Validate();
        return charge;
    }

    /// <summary>
    /// Settles the prepayments of a component that are still open for the billing period: <paramref name="amount"/> is negative for a credit
    /// (positive when a corrected statement takes part of an earlier settlement back).
    /// </summary>
    public static Charge SettleOpenPrepayments(Guid leaseId, RentComponentType component, DateOnly periodFrom, DateOnly periodTo, Guid statementId, DateOnly due, decimal amount, string name)
    {
        if (component is not (RentComponentType.OperatingCostPrepayment or RentComponentType.HeatingCostPrepayment))
        {
            throw new ArgumentException("Nur Vorauszahlungen lassen sich ausgleichen.", nameof(component));
        }

        var charge = new Charge
        {
            LeaseId = leaseId,
            Kind = ChargeType.PrepaymentSettlement,
            Component = component,
            PeriodFrom = periodFrom,
            PeriodTo = periodTo,
            StatementId = statementId,
            Due = due,
            Amount = amount,
            Name = name,
        };
        charge.Validate();
        return charge;
    }

    /// <summary>Credit of an acknowledged rent reduction for one service month; <paramref name="amount"/> is negative.</summary>
    public static Charge Reduction(Guid leaseId, Guid reductionId, DateOnly serviceMonth, DateOnly due, decimal amount, string name)
    {
        if (serviceMonth.Day != 1)
        {
            throw new ArgumentException("Der Leistungsmonat beginnt am Ersten.", nameof(serviceMonth));
        }

        var charge = new Charge
        {
            LeaseId = leaseId,
            Kind = ChargeType.RentReduction,
            ReductionId = reductionId,
            ServiceMonth = serviceMonth,
            Due = due,
            Amount = amount,
            Name = name,
        };
        charge.Validate();
        return charge;
    }

    /// <summary>Adjusts an automatic monthly rent to changed lease data.</summary>
    public bool Adjust(DateOnly due, decimal amount, string name)
    {
        if (!Generated)
        {
            throw new InvalidOperationException("Nur automatisch erzeugte Posten werden angeglichen.");
        }

        if (Due == due && Amount == amount && Name == name)
        {
            return false;
        }

        Due = due;
        Amount = amount;
        Name = name;
        return true;
    }

    public void Update(ChargeType kind, DateOnly due, decimal amount, string name)
    {
        if (Generated || Kind == ChargeType.PrepaymentSettlement || kind is ChargeType.Rent or ChargeType.RentReduction or ChargeType.PrepaymentSettlement)
        {
            throw new RuleViolationException("Monatsmieten, Mietminderungen und der Ausgleich offener Vorauszahlungen ergeben sich aus Vertrag, Minderung und Abrechnung; Korrekturen bitte als eigene Sollstellung.");
        }

        Kind = kind;
        Due = due;
        Amount = amount;
        Name = name;
        Validate();
    }

    private void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        if (Amount == 0)
        {
            throw new RuleViolationException("Der Betrag darf nicht 0 sein.");
        }

        if (decimal.Round(Amount, 2) != Amount)
        {
            throw new RuleViolationException("Beträge haben höchstens zwei Nachkommastellen.");
        }

        if (Kind == ChargeType.Refund && Amount > 0)
        {
            throw new RuleViolationException("Eine Erstattung ist ein Guthaben des Mieters und wird negativ erfasst.");
        }

        if (Kind == ChargeType.RentReduction && Amount > 0)
        {
            throw new RuleViolationException("Eine Mietminderung ist ein Guthaben des Mieters und wird negativ erfasst.");
        }
    }
}

public enum PaymentOrigin
{
    Manual = 0,
    Bank = 1,

    /// <summary>Booked by the deposit account: a received deposit settling the deposit claim, or a set-off of the deposit against a claim.</summary>
    Deposit = 2,
}

/// <summary>
/// Payment by the tenant (positive) or payout to the tenant (negative, e.g. a paid-out credit).
/// </summary>
public sealed class Payment : Entity
{
    private Payment()
    {
    }

    public Payment(Guid leaseId, DateOnly date, decimal amount, PaymentOrigin origin = PaymentOrigin.Manual)
    {
        LeaseId = leaseId;
        Date = date;
        Amount = amount;
        Origin = origin;
        Validate();
    }

    public Guid LeaseId { get; private set; }

    /// <summary>Day the payment was received (value date), decisive for the cash-basis principle.</summary>
    public DateOnly Date { get; private set; }

    public decimal Amount { get; private set; }

    public PaymentOrigin Origin { get; private set; }

    /// <summary>Purpose shown to the tenant (account, portal, statements): the bank's purpose or the manually entered one.</summary>
    public string? Purpose { get; set; }

    /// <summary>Internal remark of the administration (from the bank assignment); never shown to the tenant.</summary>
    public string? Note { get; set; }

    /// <summary>Tenant's designation of payment (§ 366 Abs. 1 BGB): settle this claim first.</summary>
    public Guid? ChargeId { get; set; }

    /// <summary>
    /// A returned direct debit: this booking takes back the payment with this id (same lease, opposite amount). Both bookings stay in the account but
    /// leave the allocation, so the claims the payment had settled are open again. Neither counts as income or as a payout.
    /// </summary>
    public Guid? ReversesPaymentId { get; private set; }

    public bool IsReversal => ReversesPaymentId is not null;

    /// <summary>The entry of the deposit account this payment belongs to (<see cref="PaymentOrigin.Deposit"/>); it changes and disappears with it.</summary>
    public Guid? DepositEntryId { get; set; }

    /// <summary>The booking of a returned direct debit (<c>Rücklastschrift</c>) for <paramref name="original"/>, dated with the day the bank booked the return.</summary>
    public static Payment ReversalOf(Payment original, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.Amount <= 0 || original.IsReversal)
        {
            throw new RuleViolationException("Nur eine eingegangene Zahlung lässt sich durch eine Rücklastschrift stornieren.");
        }

        return new Payment(original.LeaseId, date, -original.Amount, PaymentOrigin.Bank) { ReversesPaymentId = original.Id };
    }

    public void Update(DateOnly date, decimal amount)
    {
        Date = date;
        Amount = amount;
        Validate();
    }

    private void Validate()
    {
        if (Amount == 0 || decimal.Round(Amount, 2) != Amount)
        {
            throw new RuleViolationException("Bitte einen Betrag ungleich 0 mit höchstens zwei Nachkommastellen angeben.");
        }
    }
}

public enum AllocationOrder
{
    /// <summary>§§ 366, 367 BGB: costs → interest → oldest claim.</summary>
    Statutory = 0,

    /// <summary>Only after due date; costs and interest take no precedence.</summary>
    OldestFirst = 1,

    /// <summary>Monthly rents first (oldest first), then all other claims.</summary>
    RentFirst = 2,
}

/// <summary>Accounting settings (exactly one record).</summary>
public sealed class FinanceSettings : Entity
{
    /// <summary>From this month on the job creates monthly rents; empty = no automatic charges yet.</summary>
    public DateOnly? AccountingStart { get; private set; }

    public AllocationOrder Allocation { get; set; }

    /// <summary>Dunning: days after the due date until a claim counts as arrears (grace period).</summary>
    public int DunningGraceDays { get; set; } = DunningRules.Default.GraceDays;

    /// <summary>Days after the payment reminder until the first notice is proposed.</summary>
    public int DaysUntilFirstNotice { get; set; } = DunningRules.Default.DaysUntilFirstNotice;

    /// <summary>Days after the first notice until the second notice is proposed.</summary>
    public int DaysUntilSecondNotice { get; set; } = DunningRules.Default.DaysUntilSecondNotice;

    /// <summary>Payment period set in the dunning letter, in days from the letter date.</summary>
    public int DunningDeadlineDays { get; set; } = DunningRules.Default.DeadlineDays;

    /// <summary>Arrears below this amount are not dunned.</summary>
    public decimal DunningMinimumAmount { get; set; } = DunningRules.Default.MinimumAmount;

    /// <summary>Dunning fee per level (actual costs only); 0 = none.</summary>
    public decimal ReminderFee { get; set; }

    public decimal FirstNoticeFee { get; set; }

    public decimal SecondNoticeFee { get; set; }

    /// <summary>Whether default interest is calculated and demanded from the first notice on.</summary>
    public bool ChargeDefaultInterest { get; set; }

    /// <summary>Basiszinssatz (§ 247 BGB) in percent p.a. as currently valid; may be negative. Empty = no interest.</summary>
    public decimal? BaseRate { get; set; }

    /// <summary>When the base rate was last maintained (it changes on 1 January and 1 July).</summary>
    public DateOnly? BaseRateAsOf { get; set; }

    /// <summary>Margin over the base rate in percentage points (§ 288 Abs. 1 BGB: 5 for consumers).</summary>
    public decimal InterestMarginPoints { get; set; } = DunningRules.Default.InterestMarginPoints;

    public DunningRules DunningRules => new(
        DunningGraceDays, DaysUntilFirstNotice, DaysUntilSecondNotice, DunningDeadlineDays, DunningMinimumAmount,
        ReminderFee, FirstNoticeFee, SecondNoticeFee, ChargeDefaultInterest, BaseRate, InterestMarginPoints);

    public void SetAccountingStart(DateOnly? from) =>
        AccountingStart = from is { } day ? new DateOnly(day.Year, day.Month, 1) : null;
}
