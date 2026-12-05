using System.Globalization;
using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Admin;
using Elocaro.Application.Common;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Application.Todos;
using Elocaro.Domain.Common;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Leases;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Elocaro.Infrastructure.Finance;

internal sealed class TenantAccounts(ElocaroDbContext db, TimeProvider clock, IDepositBooking deposits) : ITenantAccounts
{
    public async Task<TenantAccount?> GetAsync(Guid leaseId, CancellationToken cancellationToken = default)
    {
        var lease = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).SingleOrDefaultAsync(v => v.Id == leaseId, cancellationToken);
        if (lease is null)
        {
            return null;
        }

        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        var (rentalUnit, tenant) = (await LeaseDescriptions.OfAsync(db, [lease], cancellationToken))[lease.Id];
        var charges = await db.Set<Charge>().AsNoTracking().Where(s => s.LeaseId == leaseId).ToListAsync(cancellationToken);
        var payments = await db.Set<Payment>().AsNoTracking().Where(z => z.LeaseId == leaseId).ToListAsync(cancellationToken);
        var result = Allocate(charges, payments, settings.Allocation);
        var today = GermanTime.Today(clock.GetUtcNow());

        var lines = charges.Select(s => (Date: s.Due, Order: RankOrder(s), s.Id, Row: (Func<decimal, AccountEntry>)(balance => new AccountEntry(
                s.Id, EntryType.Charge, s.Due, s.Name, s.Kind, Math.Max(s.Amount, 0), Math.Max(-s.Amount, 0), balance,
                s.Amount > 0 ? result.Open[s.Id] : null, s.Generated, null, s.Note)), Amount: s.Amount))
            .Concat(payments.Select(z => (Date: z.Date, Order: 1000, z.Id, Row: (Func<decimal, AccountEntry>)(balance => new AccountEntry(
                z.Id, EntryType.Payment, z.Date, PaymentText(z), null, Math.Max(-z.Amount, 0), Math.Max(z.Amount, 0), balance,
                null, false, z.Origin, z.Purpose, z.ChargeId, z.Note)), Amount: -z.Amount)))
            .OrderBy(z => z.Date).ThenBy(z => z.Order).ThenBy(z => z.Id);

        var bookings = new List<AccountEntry>();
        var running = 0m;
        foreach (var line in lines)
        {
            running += line.Amount;
            bookings.Add(line.Row(running));
        }

        // Same calculation as the open items: a disputed rent reduction is withheld on purpose and is not due (nor dunned).
        var disputedReductions = await db.Set<RentReduction>().AsNoTracking().Where(r => r.LeaseId == leaseId && r.Status == RentReductionStatus.Disputed).ToListAsync(cancellationToken);
        var dueItems = charges.Where(s => s.Amount > 0 && s.Due <= today && result.Open[s.Id] > 0).Select(s => (Charge: s, Open: result.Open[s.Id]));
        var due = DisputedAmounts.Apply(dueItems, DisputedAmounts.ByMonth(charges, disputedReductions, lease.Term, today)).Sum(i => i.Open);
        return new TenantAccount(lease.Id, rentalUnit, tenant, settings.AccountingStart, bookings, running, due,
            AnnualValues(charges, payments, result), settings.Allocation);
    }

    public async Task<int> GenerateChargesAsync(Guid? leaseId = null, CancellationToken cancellationToken = default)
    {
        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        if (settings.AccountingStart is not { } from)
        {
            return 0;
        }

        var today = GermanTime.Today(clock.GetUtcNow());
        var toMonth = new DateOnly(today.Year, today.Month, 1);
        var query = db.Set<Lease>().AsNoTracking().Include(v => v.Components).AsQueryable();
        if (leaseId is { } id)
        {
            query = query.Where(v => v.Id == id);
        }

        var leases = await query.ToListAsync(cancellationToken);
        var leaseIds = leases.Select(v => v.Id).ToList();
        var existingByLease = (await db.Set<Charge>().Where(s => s.Kind == ChargeType.Rent && leaseIds.Contains(s.LeaseId)).ToListAsync(cancellationToken))
            .ToLookup(s => s.LeaseId);
        var reductions = (await db.Set<RentReduction>().AsNoTracking().Where(r => leaseIds.Contains(r.LeaseId)).ToListAsync(cancellationToken)).ToLookup(r => r.LeaseId);
        var existingReductions = (await db.Set<Charge>().Where(s => s.Kind == ChargeType.RentReduction && leaseIds.Contains(s.LeaseId)).ToListAsync(cancellationToken))
            .ToLookup(s => s.LeaseId);

        var changes = 0;
        foreach (var lease in leases)
        {
            var existing = existingByLease[lease.Id].ToDictionary(s => (s.ServiceMonth!.Value, s.Component!.Value));
            var target = new HashSet<(DateOnly, RentComponentType)>();
            foreach (var month in ChargeCalculation.Months(lease, from, toMonth))
            {
                // Due on the n-th working day; if the tenant moves in during the month, no earlier than the move-in day.
                var due = WorkingDays.NthWorkingDay(month.Year, month.Month, lease.DueOnWorkingDay);
                if (lease.Start > due)
                {
                    due = lease.Start;
                }

                foreach (var items in ChargeCalculation.Month(lease, month.Year, month.Month, from))
                {
                    target.Add((month, items.Component));
                    if (existing.TryGetValue((month, items.Component), out var charge))
                    {
                        changes += charge.Adjust(due, items.Amount, items.Name) ? 1 : 0;
                    }
                    else
                    {
                        db.Add(Charge.MonthlyRent(lease.Id, month, items.Component, due, items.Amount, items.Name));
                        changes++;
                    }
                }
            }

            // Lease shortened, component dropped or accounting start moved.
            foreach (var surplus in existing.Where(b => !target.Contains(b.Key)))
            {
                db.Remove(surplus.Value);
                changes++;
            }

            changes += SyncReductions(lease, from, toMonth, reductions[lease.Id], existingReductions[lease.Id]);
        }

        await db.SaveChangesAsync(cancellationToken);
        return changes;
    }

    public async Task<AccountingStartImpact> PreviewAccountingStartAsync(DateOnly newStart, CancellationToken cancellationToken = default)
    {
        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        var firstMonth = new DateOnly(newStart.Year, newStart.Month, 1);
        var leaseIds = await db.Set<Charge>().AsNoTracking()
            .Where(s => s.Kind == ChargeType.Rent && s.ServiceMonth < firstMonth).Select(s => s.LeaseId).Distinct().ToListAsync(cancellationToken);
        var charges = (await db.Set<Charge>().AsNoTracking().Where(s => leaseIds.Contains(s.LeaseId)).ToListAsync(cancellationToken)).ToLookup(s => s.LeaseId);
        var payments = (await db.Set<Payment>().AsNoTracking().Where(z => leaseIds.Contains(z.LeaseId)).ToListAsync(cancellationToken)).ToLookup(z => z.LeaseId);
        int removed = 0, paid = 0;
        foreach (var leaseId in leaseIds)
        {
            var result = Allocate(charges[leaseId].ToList(), payments[leaseId].ToList(), settings.Allocation);
            foreach (var charge in charges[leaseId].Where(s => s.Kind == ChargeType.Rent && s.ServiceMonth < firstMonth))
            {
                removed++;
                paid += result.Settled(charge.Id) > 0 ? 1 : 0;
            }
        }

        return new AccountingStartImpact(removed, paid);
    }

    /// <summary>One credit per month for each granted rent reduction (idempotent); credits of changed, disputed or removed reductions disappear.</summary>
    private int SyncReductions(Lease lease, DateOnly from, DateOnly toMonth, IEnumerable<RentReduction> reductions, IEnumerable<Charge> existingCredits)
    {
        var existing = existingCredits.ToDictionary(s => (s.ReductionId!.Value, s.ServiceMonth!.Value));
        var target = new HashSet<(Guid, DateOnly)>();
        var changes = 0;
        foreach (var reduction in reductions.Where(r => r.Grants))
        {
            foreach (var month in ChargeCalculation.Months(lease, from, toMonth))
            {
                if (ChargeCalculation.Bounds(lease, month.Year, month.Month, from) is not { } active)
                {
                    continue;
                }

                var rent = ChargeCalculation.Month(lease, month.Year, month.Month, from).Sum(i => i.Amount);
                var amount = reduction.AmountFor(month, rent, active);
                if (amount == 0)
                {
                    continue;
                }

                var due = WorkingDays.NthWorkingDay(month.Year, month.Month, lease.DueOnWorkingDay);
                if (lease.Start > due)
                {
                    due = lease.Start;
                }

                var name = $"Mietminderung {month.Month:00}/{month.Year}" + (reduction.Percent is { } percent ? $" ({percent.ToString("0.##", CultureInfo.GetCultureInfo("de-DE"))} %)" : "");
                target.Add((reduction.Id, month));
                if (existing.TryGetValue((reduction.Id, month), out var credit))
                {
                    changes += credit.Adjust(due, -amount, name) ? 1 : 0;
                }
                else
                {
                    db.Add(Charge.Reduction(lease.Id, reduction.Id, month, due, -amount, name));
                    changes++;
                }
            }
        }

        foreach (var surplus in existing.Where(c => !target.Contains(c.Key)))
        {
            db.Remove(surplus.Value);
            changes++;
        }

        return changes;
    }

    public Task<Result> CreateChargeAsync(Guid leaseId, ChargeInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            await ValidateLeaseAsync(leaseId, cancellationToken);
            if (input.Kind is ChargeType.Rent or ChargeType.RentReduction or ChargeType.PrepaymentSettlement)
            {
                throw new RuleViolationException("Monatsmieten, Mietminderungen und der Ausgleich offener Vorauszahlungen entstehen automatisch aus Vertrag, Minderungsvorgang und Abrechnung.");
            }

            var amount = input.Amount ?? 0m;
            var charge = new Charge(
                leaseId,
                input.Kind,
                input.Due ?? throw new RuleViolationException("Bitte das Fälligkeitsdatum angeben."),
                input.Kind == ChargeType.Refund ? -amount : amount,
                string.IsNullOrWhiteSpace(input.Name) ? DefaultText(input.Kind) : input.Name.Trim())
            {
                Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim(),
            };
            db.Add(charge);
            await db.SaveChangesAsync(cancellationToken);
            return charge.Id;
        });

    public Task<Result> DeleteChargeAsync(Guid chargeId, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var charge = await db.Set<Charge>().SingleOrDefaultAsync(s => s.Id == chargeId, cancellationToken) ?? throw new NotFoundException();
            if (charge.Generated)
            {
                throw new RuleViolationException("Monatsmieten ergeben sich aus dem Vertrag und Minderungen aus dem Minderungsvorgang; sie lassen sich nicht löschen. Bei Bedarf eine Gutschrift (Erstattung) anlegen oder die Minderung ändern.");
            }

            // Payments of the deposit account never move on to other claims: a set-off has to be changed there first, a received deposit
            // stays in the deposit account.
            var fromDeposit = await db.Set<Payment>().Where(z => z.ChargeId == chargeId && z.DepositEntryId != null).ToListAsync(cancellationToken);
            if (fromDeposit.Count > 0 && charge.Kind != ChargeType.Deposit)
            {
                throw new RuleViolationException("Die Forderung ist mit der Kaution verrechnet. Ändern oder löschen Sie zuerst die Verrechnung im Mietvertrag unter „Kaution“.");
            }

            db.RemoveRange(fromDeposit);

            // Payment allocations to this receivable are dropped (FK ON DELETE SET NULL does not apply to soft deletion).
            await db.Set<Payment>().Where(z => z.ChargeId == chargeId && z.DepositEntryId == null).ExecuteUpdateAsync(u => u.SetProperty(z => z.ChargeId, (Guid?)null), cancellationToken);
            db.Remove(charge);
            await db.SaveChangesAsync(cancellationToken);
            return charge.Id;
        });

    public Task<Result> UpdateChargeAsync(Guid chargeId, ChargeInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var charge = await db.Set<Charge>().SingleOrDefaultAsync(s => s.Id == chargeId, cancellationToken) ?? throw new NotFoundException();
            if (charge.Generated)
            {
                throw new RuleViolationException("Monatsmieten und Mietminderungen ergeben sich aus Vertrag und Minderungsvorgang; Korrekturen bitte dort oder als eigene Sollstellung.");
            }

            var amount = input.Amount ?? 0m;
            charge.Update(
                input.Kind,
                input.Due ?? throw new RuleViolationException("Bitte das Fälligkeitsdatum angeben."),
                input.Kind == ChargeType.Refund ? -amount : amount,
                string.IsNullOrWhiteSpace(input.Name) ? DefaultText(input.Kind) : input.Name.Trim());
            charge.Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
            await db.SaveChangesAsync(cancellationToken);
            return charge.Id;
        });

    public Task<Result> RecordPaymentAsync(Guid leaseId, PaymentInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            await ValidateLeaseAsync(leaseId, cancellationToken);
            if (input.ChargeId is { } specific && !await db.Set<Charge>().AnyAsync(s => s.Id == specific && s.LeaseId == leaseId, cancellationToken))
            {
                throw new RuleViolationException("Die gewählte Forderung gehört nicht zu diesem Mietverhältnis.");
            }

            if (!input.Payout && await IsDepositClaimAsync(input.ChargeId, cancellationToken))
            {
                // Money for the deposit claim is deposit: it is recorded in the deposit account, which settles the claim.
                var entry = await deposits.BookAsync(leaseId, new DepositEntryInput { Date = input.Date, Amount = input.Amount, Note = input.Purpose, ChargeId = input.ChargeId }, null, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return entry.Id;
            }

            var amount = input.Amount ?? 0m;
            var payment = new Payment(leaseId, input.Date ?? throw new RuleViolationException("Bitte das Zahlungsdatum angeben."), input.Payout ? -amount : amount)
            {
                Purpose = string.IsNullOrWhiteSpace(input.Purpose) ? null : input.Purpose.Trim(),
                ChargeId = input.Payout ? null : input.ChargeId,
            };
            db.Add(payment);
            await db.SaveChangesAsync(cancellationToken);
            return payment.Id;
        });

    public Task<Result> UpdatePaymentAsync(Guid paymentId, PaymentInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var payment = await db.Set<Payment>().SingleOrDefaultAsync(z => z.Id == paymentId, cancellationToken) ?? throw new NotFoundException();
            EnsureManual(payment);

            await EnsureNotReversedAsync(payment.Id, cancellationToken);
            if (input.ChargeId is { } specific && !await db.Set<Charge>().AnyAsync(s => s.Id == specific && s.LeaseId == payment.LeaseId, cancellationToken))
            {
                throw new RuleViolationException("Die gewählte Forderung gehört nicht zu diesem Mietverhältnis.");
            }

            if (!input.Payout && await IsDepositClaimAsync(input.ChargeId, cancellationToken))
            {
                throw new RuleViolationException("Eine bestehende Zahlung lässt sich nicht auf die Kaution umbuchen. Löschen Sie sie und buchen Sie den Eingang im Mietvertrag unter „Kaution“.");
            }

            var amount = input.Amount ?? 0m;
            payment.Update(input.Date ?? throw new RuleViolationException("Bitte das Zahlungsdatum angeben."), input.Payout ? -amount : amount);
            payment.Purpose = string.IsNullOrWhiteSpace(input.Purpose) ? null : input.Purpose.Trim();
            payment.ChargeId = input.Payout ? null : input.ChargeId;
            await db.SaveChangesAsync(cancellationToken);
            return payment.Id;
        });

    public Task<Result> DeletePaymentAsync(Guid paymentId, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var payment = await db.Set<Payment>().SingleOrDefaultAsync(z => z.Id == paymentId, cancellationToken) ?? throw new NotFoundException();
            EnsureManual(payment);

            await EnsureNotReversedAsync(payment.Id, cancellationToken);
            db.Remove(payment);
            await db.SaveChangesAsync(cancellationToken);
            return payment.Id;
        });

    private Task<bool> IsDepositClaimAsync(Guid? chargeId, CancellationToken cancellationToken) =>
        db.Set<Charge>().AnyAsync(c => c.Id == chargeId && c.Kind == ChargeType.Deposit, cancellationToken);

    private static void EnsureManual(Payment payment)
    {
        if (payment.Origin == PaymentOrigin.Deposit)
        {
            throw new RuleViolationException("Zahlungen aus der Kaution werden im Mietvertrag unter „Kaution“ geändert.");
        }

        if (payment.Origin != PaymentOrigin.Manual)
        {
            throw new RuleViolationException("Zahlungen aus dem Bankimport werden über die Zuordnung des Umsatzes geändert.");
        }
    }

    private async Task EnsureNotReversedAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        if (await db.Set<Payment>().AnyAsync(z => z.ReversesPaymentId == paymentId, cancellationToken))
        {
            throw new RuleViolationException("Die Zahlung wurde durch eine Rücklastschrift storniert und lässt sich nicht mehr ändern. Machen Sie zuerst die Zuordnung der Rücklastschrift im Bankabgleich rückgängig.");
        }
    }

    public Task<IReadOnlyList<OpenItem>> OpenItemsAsync(CancellationToken cancellationToken = default) => OpenItemsAsync(null, cancellationToken);

    public Task<IReadOnlyList<OpenItem>> OpenItemsForLeaseAsync(Guid leaseId, CancellationToken cancellationToken = default) => OpenItemsAsync(leaseId, cancellationToken);

    private async Task<IReadOnlyList<OpenItem>> OpenItemsAsync(Guid? onlyLease, CancellationToken cancellationToken)
    {
        var today = GermanTime.Today(clock.GetUtcNow());
        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        var chargeQuery = db.Set<Charge>().AsNoTracking();
        var paymentQuery = db.Set<Payment>().AsNoTracking();
        if (onlyLease is { } only)
        {
            chargeQuery = chargeQuery.Where(s => s.LeaseId == only);
            paymentQuery = paymentQuery.Where(z => z.LeaseId == only);
        }

        var charges = (await chargeQuery.ToListAsync(cancellationToken)).ToLookup(s => s.LeaseId);
        var payments = (await paymentQuery.ToListAsync(cancellationToken)).ToLookup(z => z.LeaseId);
        var leaseIds = charges.Select(g => g.Key).ToList();
        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Where(v => leaseIds.Contains(v.Id)).ToListAsync(cancellationToken);
        var descriptions = await LeaseDescriptions.OfAsync(db, leases, cancellationToken);

        var disputedReductions = (await db.Set<RentReduction>().AsNoTracking().Where(r => r.Status == RentReductionStatus.Disputed && leaseIds.Contains(r.LeaseId)).ToListAsync(cancellationToken))
            .ToLookup(r => r.LeaseId);

        var items = new List<OpenItem>();
        foreach (var lease in leases)
        {
            var result = Allocate(charges[lease.Id].ToList(), payments[lease.Id].ToList(), settings.Allocation);
            var (rentalUnit, tenant) = descriptions[lease.Id];

            // A disputed rent reduction is withheld by the tenant on purpose: that part is neither dunned nor charged interest.
            var due = charges[lease.Id].Where(s => s.Amount > 0 && s.Due <= today && result.Open[s.Id] > 0).Select(s => (Charge: s, Open: result.Open[s.Id]));
            var disputed = DisputedAmounts.ByMonth(charges[lease.Id], disputedReductions[lease.Id], lease.Term, today);
            items.AddRange(DisputedAmounts.Apply(due, disputed)
                .Where(i => i.Open > 0)
                .Select(i => new OpenItem(i.Charge.Id, lease.Id, rentalUnit, tenant, i.Charge.Kind, i.Charge.Name, i.Charge.Due, i.Charge.Amount, i.Open, today.DayNumber - i.Charge.Due.DayNumber,
                    [.. result.Shares.Where(a => a.ClaimId == i.Charge.Id).Select(a => new Settlement(a.Date, a.Amount))], i.Disputed)));
        }
        return items.OrderBy(p => p.Due).ThenBy(p => p.RentalUnit, StringComparer.CurrentCulture).ThenBy(p => RankOrder(charges[p.LeaseId].Single(s => s.Id == p.ChargeId))).ToList();
    }

    /// <summary>Receivables: positive charges and payouts; credits: payments and credit notes.</summary>
    internal static AllocationResult Allocate(IReadOnlyCollection<Charge> charges, IReadOnlyCollection<Payment> payments, AllocationOrder order)
    {
        // A returned direct debit takes the payment back: both bookings leave the allocation, so the claims the payment had settled are open again.
        var reversed = payments.Where(z => z.ReversesPaymentId is not null).SelectMany(z => new[] { z.Id, z.ReversesPaymentId!.Value }).ToHashSet();
        if (reversed.Count > 0)
        {
            payments = [.. payments.Where(z => !reversed.Contains(z.Id))];
        }

        var claims = charges.Where(s => s.Amount > 0).Select(s => new AllocationItem(s.Id, s.Due, s.Amount, s.Rank, s.Automatic))
            .Concat(payments.Where(z => z.Amount < 0).Select(z => new AllocationItem(z.Id, z.Date, -z.Amount)));
        var credit = payments.Where(z => z.Amount > 0).Select(z => new AllocationItem(z.Id, z.Date, z.Amount, Designation: z.ChargeId))
            .Concat(charges.Where(s => s.Amount < 0).Select(s => new AllocationItem(s.Id, s.Due, -s.Amount, Designation: DesignatedRent(s, charges), DesignatedClaims: DesignatedPrepayments(s, charges))));
        return Allocation.Distribute(claims, credit, order);
    }

    /// <summary>The credit of a rent reduction settles the rent of its month first and not an older fee or arrears.</summary>
    private static Guid? DesignatedRent(Charge credit, IReadOnlyCollection<Charge> charges) =>
        credit.Kind != ChargeType.RentReduction ? null
            : charges.Where(s => s.Kind == ChargeType.Rent && s.Amount > 0 && s.ServiceMonth == credit.ServiceMonth)
                .OrderByDescending(s => s.Amount).ThenBy(s => s.Id).Select(s => (Guid?)s.Id).FirstOrDefault();

    /// <summary>The settlement of open prepayments settles the prepayments of its component in the billing period, oldest first, and not an older fee or arrears.</summary>
    private static List<Guid>? DesignatedPrepayments(Charge credit, IReadOnlyCollection<Charge> charges) =>
        credit.Kind != ChargeType.PrepaymentSettlement || credit.PeriodFrom is not { } from || credit.PeriodTo is not { } to ? null
            : [.. charges.Where(s => s.Kind == ChargeType.Rent && s.Amount > 0 && s.Component == credit.Component && s.ServiceMonth >= from && s.ServiceMonth <= to)
                .OrderBy(s => s.ServiceMonth).ThenBy(s => s.Id).Select(s => s.Id)];

    private static List<AnnualValue> AnnualValues(List<Charge> charges, List<Payment> payments, AllocationResult result)
    {
        var rents = charges.Where(s => s.Automatic).ToDictionary(s => s.Id);
        var target = rents.Values.Select(s => (s.ServiceMonth!.Value.Year, s.Component!.Value, Debit: s.Amount, Settled: result.Settled(s.Id), Inflow: 0m));
        // Inflow is money received: credit notes (refunds, rent reductions) settle debit but are no payment under § 11 EStG.
        var received = payments.Where(z => z.Amount > 0).Select(z => z.Id).ToHashSet();
        var inflow = result.Shares.Where(a => rents.ContainsKey(a.ClaimId) && received.Contains(a.CreditId))
            .Select(a => (a.Date.Year, rents[a.ClaimId].Component!.Value, Debit: 0m, Settled: 0m, Inflow: a.Amount));
        return target.Concat(inflow)
            .GroupBy(w => (w.Year, w.Value))
            .Select(g => new AnnualValue(g.Key.Year, g.Key.Value, g.Sum(w => w.Debit), g.Sum(w => w.Settled), g.Sum(w => w.Inflow)))
            .OrderByDescending(w => w.Year).ThenBy(w => w.Component)
            .ToList();
    }

    private async Task ValidateLeaseAsync(Guid leaseId, CancellationToken cancellationToken)
    {
        if (!await db.Set<Lease>().AnyAsync(v => v.Id == leaseId, cancellationToken))
        {
            throw new NotFoundException();
        }
    }

    /// <summary>On the same day: components of the monthly rent in a fixed order, then other receivables.</summary>
    private static int RankOrder(Charge s) => s.Component is { } b ? (int)b : 100;

    private static string PaymentText(Payment z) => (z.IsReversal ? "Rücklastschrift" : z.Amount < 0 ? "Auszahlung" : "Zahlung") + (z.Purpose is { } purpose ? $": {purpose}" : "");

    internal static string DefaultText(ChargeType kind) => kind switch
    {
        ChargeType.AdditionalPayment => "Nachzahlung",
        ChargeType.Refund => "Erstattung (Guthaben)",
        ChargeType.DunningFee => "Mahngebühr",
        ChargeType.ReturnedDebitFee => "Rücklastschriftgebühr",
        ChargeType.DefaultInterest => "Verzugszinsen",
        ChargeType.Damages => "Schadensersatz",
        ChargeType.Deposit => "Kaution",
        ChargeType.BalanceCarriedForward => "Saldovortrag",
        ChargeType.PrepaymentSettlement => "Ausgleich offener Vorauszahlungen",
        ChargeType.Rent => "Miete",
        _ => "Sonstige Forderung",
    };
}

internal sealed class FinanceSettingsService(ElocaroDbContext db, IModuleState modules) : IFinanceSettings
{
    public async Task<FinanceSettingsInput> GetAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetOrCreateAsync(db, cancellationToken);
        return new FinanceSettingsInput
        {
            AccountingStart = settings.AccountingStart,
            Allocation = settings.Allocation,
            DunningGraceDays = settings.DunningGraceDays,
            DaysUntilFirstNotice = settings.DaysUntilFirstNotice,
            DaysUntilSecondNotice = settings.DaysUntilSecondNotice,
            DunningDeadlineDays = settings.DunningDeadlineDays,
            DunningMinimumAmount = settings.DunningMinimumAmount,
            ReminderFee = settings.ReminderFee,
            FirstNoticeFee = settings.FirstNoticeFee,
            SecondNoticeFee = settings.SecondNoticeFee,
            ChargeDefaultInterest = settings.ChargeDefaultInterest,
            BaseRate = settings.BaseRate,
            BaseRateAsOf = settings.BaseRateAsOf,
            InterestMarginPoints = settings.InterestMarginPoints,
        };
    }

    public async Task SaveAsync(FinanceSettingsInput data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var settings = await GetOrCreateAsync(db, cancellationToken);
        if (db.Entry(settings).State == EntityState.Detached)
        {
            db.Add(settings);
        }

        settings.SetAccountingStart(data.AccountingStart);
        settings.Allocation = data.Allocation;
        settings.DunningGraceDays = data.DunningGraceDays;
        settings.DaysUntilFirstNotice = data.DaysUntilFirstNotice;
        settings.DaysUntilSecondNotice = data.DaysUntilSecondNotice;
        settings.DunningDeadlineDays = data.DunningDeadlineDays;
        settings.DunningMinimumAmount = data.DunningMinimumAmount ?? 0m;
        settings.ReminderFee = data.ReminderFee ?? 0m;
        settings.FirstNoticeFee = data.FirstNoticeFee ?? 0m;
        settings.SecondNoticeFee = data.SecondNoticeFee ?? 0m;
        settings.ChargeDefaultInterest = data.ChargeDefaultInterest;
        settings.BaseRate = data.BaseRate;
        settings.BaseRateAsOf = data.BaseRate is null ? null : data.BaseRateAsOf;
        settings.InterestMarginPoints = data.InterestMarginPoints ?? DunningRules.Default.InterestMarginPoints;
        await db.SaveChangesAsync(cancellationToken);
        await modules.RefreshUsageAsync(cancellationToken);
    }

    /// <summary>The single record, or an unsaved one with default values.</summary>
    internal static async Task<FinanceSettings> GetOrCreateAsync(ElocaroDbContext db, CancellationToken cancellationToken) =>
        await db.Set<FinanceSettings>().OrderBy(f => f.CreatedAt).FirstOrDefaultAsync(cancellationToken) ?? new FinanceSettings();
}

/// <summary>Creates the monthly rents of the current month daily (idempotent) and catches up on missing ones.</summary>
[DisallowConcurrentExecution]
internal sealed class ChargeJob(ITenantAccounts accounts) : IJob
{
    public static readonly JobKey Key = new("charges", "finance");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await accounts.GenerateChargesAsync(null, cancellationToken);
    }
}

/// <summary>Dashboard: accounting start missing; overdue arrears.</summary>
internal sealed class FinanceTodos(ElocaroDbContext db, ITenantAccounts accounts) : ITodoSource
{
    public async Task<IReadOnlyList<TodoItem>> TodosAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsInRole(Roles.Admin) && !user.HasClaim(Permissions.ClaimType, nameof(AccessRight.Finance)))
        {
            return [];
        }

        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        if (settings.AccountingStart is null)
        {
            return await db.Set<Lease>().AnyAsync(cancellationToken)
                ? [new TodoItem("Finanzen", "Buchhaltungsbeginn festlegen", "/verwaltung/finanzen/einstellungen", Urgency.Soon,
                    "Ab diesem Monat entstehen die Monatsmieten automatisch; ältere Rückstände als Saldovortrag erfassen.")]
                : [];
        }

        var open = await accounts.OpenItemsAsync(cancellationToken);
        if (open.Count == 0)
        {
            return [];
        }

        var leases = open.Select(p => p.LeaseId).Distinct().Count();
        return [new TodoItem("Finanzen", $"Rückstände: {open.Sum(p => p.Open).ToString("#,##0.00 €", CultureInfo.GetCultureInfo("de-DE"))} bei {leases} Mietverhältnis{(leases == 1 ? "" : "sen")}",
            "/verwaltung/finanzen/offene-posten", open.Any(p => p.DaysOverdue > 30) ? Urgency.Urgent : Urgency.Soon,
            "Zahlungen erfassen bzw. Bankumsätze zuordnen, sonst mahnen.", open.Min(p => p.Due))];
    }
}

/// <summary>Tenant accounts of a person's leases for the GDPR access request.</summary>
internal sealed class TenantAccountPersonalData(ElocaroDbContext db) : IPersonalDataSource
{
    public string Section => "tenantAccounts";

    public async Task<object?> DataAsync(Guid personId, CancellationToken cancellationToken = default)
    {
        var leaseIds = await db.Set<LeaseParty>().Where(p => p.PersonId == personId && p.Role == PartyRole.Tenant).Select(p => p.LeaseId).ToListAsync(cancellationToken);
        if (leaseIds.Count == 0)
        {
            return null;
        }

        var charges = await db.Set<Charge>().AsNoTracking().Where(s => leaseIds.Contains(s.LeaseId)).OrderBy(s => s.Due)
            .Select(s => new { s.LeaseId, s.Due, s.Name, s.Amount }).ToListAsync(cancellationToken);
        var payments = await db.Set<Payment>().AsNoTracking().Where(z => leaseIds.Contains(z.LeaseId)).OrderBy(z => z.Date)
            .Select(z => new { z.LeaseId, z.Date, z.Amount, z.Purpose }).ToListAsync(cancellationToken);
        return charges.Count + payments.Count == 0 ? null : new { charges, payments };
    }
}
