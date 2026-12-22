using System.Globalization;
using Elocaro.Application.Admin;
using Elocaro.Application.Bank;
using Elocaro.Application.Common;
using Elocaro.Application.Leases;
using Elocaro.Application.Receipts;
using Elocaro.Domain.Bank;
using Elocaro.Domain.Bank.Matching;
using Elocaro.Domain.Common;
using Elocaro.Domain.Datev;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Domain.People;
using Elocaro.Domain.Properties;
using Elocaro.Domain.Receipts;
using Elocaro.Domain.Statements;
using Elocaro.Domain.Tax;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Finance;
using Elocaro.Infrastructure.Leases;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Bank;

internal sealed class PaymentAssignment(ElocaroDbContext db, IDepositBooking deposits, IModuleState modules) : IPaymentAssignment
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public async Task<IReadOnlyList<InboxRow>> InboxAsync(Guid? bankAccountId = null, CancellationToken cancellationToken = default)
    {
        var query = db.Set<Transaction>().AsNoTracking().Where(u => u.Status == TransactionStatus.Open);
        if (bankAccountId is { } account)
        {
            query = query.Where(u => u.BankAccountId == account);
        }

        var transactions = await query.OrderByDescending(u => u.BookingDate).ThenByDescending(u => u.Id).ToListAsync(cancellationToken);
        if (transactions.Count == 0)
        {
            return [];
        }

        var context = await LoadAsync(cancellationToken);
        return transactions.Select(u =>
        {
            var suggestions = PaymentMatcher.Suggest(Input(u, context), context.Match);
            return new InboxRow(Row(u), suggestions.Count == 0 ? null : View(suggestions[0], u, context), Math.Max(0, suggestions.Count - 1));
        }).ToList();
    }

    public async Task<Guid?> NextOpenAsync(Guid transactionId, Guid? bankAccountId = null, CancellationToken cancellationToken = default)
    {
        var date = await db.Set<Transaction>().Where(u => u.Id == transactionId).Select(u => (DateOnly?)u.BookingDate).SingleOrDefaultAsync(cancellationToken);
        return await db.Set<Transaction>()
            .Where(u => u.Status == TransactionStatus.Open && u.Id != transactionId && (bankAccountId == null || u.BankAccountId == bankAccountId))
            .OrderByDescending(u => u.BookingDate < date || (u.BookingDate == date && u.Id.CompareTo(transactionId) < 0))
            .ThenByDescending(u => u.BookingDate).ThenByDescending(u => u.Id)
            .Select(u => (Guid?)u.Id).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<AssignmentProposal?> ProposalAsync(Guid transactionId, CancellationToken cancellationToken = default)
    {
        var transaction = await db.Set<Transaction>().AsNoTracking().SingleOrDefaultAsync(u => u.Id == transactionId, cancellationToken);
        if (transaction is null)
        {
            return null;
        }

        var account = await db.Set<BankAccount>().AsNoTracking().SingleAsync(k => k.Id == transaction.BankAccountId, cancellationToken);
        IReadOnlyList<SuggestionView> views = [];
        if (transaction.Status == TransactionStatus.Open)
        {
            var (suggestions, context) = await SuggestionsAsync(transaction, cancellationToken);
            views = suggestions.Select(s => View(s, transaction, context)).ToList();
        }

        return new AssignmentProposal(Row(transaction), account.Name, views);
    }

    public Task<Result> AssignAsync(Guid transactionId, IReadOnlyList<AssignmentPartInput> parts, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(parts);
            var transaction = await db.Set<Transaction>().SingleOrDefaultAsync(u => u.Id == transactionId, cancellationToken) ?? throw new NotFoundException();
            var inputs = parts.Where(p => !p.IsEmpty).ToList();
            var amounts = TransactionSplit.Resolve(transaction.Amount, inputs.Select(p => p.Amount).ToList());
            transaction.MarkAsAssigned();

            var costs = new List<(int Index, AssignmentPartInput Part, decimal Amount)>();
            for (var i = 0; i < inputs.Count; i++)
            {
                var part = inputs[i];
                try
                {
                    if (part.IsReturn)
                    {
                        if (part.LeaseId is not null || part.ChargeId is not null || part.DepositLeaseId is not null || part.IsCost || part.IsLoan)
                        {
                            throw new RuleViolationException("Eine Rücklastschrift lässt sich nicht zugleich einem Mieter, einer Kostenart oder einem Darlehen zuordnen.");
                        }

                        await AddReturnAsync(transaction, part, amounts[i], cancellationToken);
                    }
                    else if (part.DepositLeaseId is { } depositLease)
                    {
                        if (part.LeaseId is not null || part.ChargeId is not null || part.IsCost || part.IsLoan)
                        {
                            throw new RuleViolationException("Eine Kaution lässt sich nicht zugleich einer Mieterzahlung, einer Kostenart oder einem Darlehen zuordnen.");
                        }

                        await AddDepositAsync(transaction, depositLease, null, part.Note, amounts[i], cancellationToken);
                    }
                    else if (part.IsLoan)
                    {
                        if (part.LeaseId is not null || part.ChargeId is not null || part.IsCost)
                        {
                            throw new RuleViolationException("Eine Darlehensrate lässt sich nicht zugleich einem Mieter oder einer Kostenart zuordnen.");
                        }

                        await AddLoanInstalmentAsync(transaction, part, amounts[i], cancellationToken);
                    }
                    else if (part.IsCost)
                    {
                        if (part.LeaseId is not null || part.ChargeId is not null)
                        {
                            throw new RuleViolationException("Bitte entweder einen Mieter oder eine Kostenart angeben, nicht beides.");
                        }

                        costs.Add((i, part, -amounts[i]));
                    }
                    else
                    {
                        await AddPaymentAsync(transaction, part, amounts[i], cancellationToken);
                    }
                }
                catch (RuleViolationException ex) when (inputs.Count > 1)
                {
                    throw new RuleViolationException($"Zeile {i + 1}: {ex.Message}");
                }
            }

            await AddCostsAsync(transaction, costs, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return transaction.Id;
        });

    public async Task<Result> AcceptAsync(Guid transactionId, int rank = 0, CancellationToken cancellationToken = default)
    {
        var transaction = await db.Set<Transaction>().AsNoTracking().SingleOrDefaultAsync(u => u.Id == transactionId, cancellationToken);
        if (transaction is null)
        {
            return Command.NotFound;
        }

        var (suggestions, _) = await SuggestionsAsync(transaction, cancellationToken);
        if (rank < 0 || rank >= suggestions.Count)
        {
            return Result.Failed("Für diesen Umsatz gibt es keinen Vorschlag.");
        }

        var suggestion = suggestions[rank];
        switch (suggestion.Kind)
        {
            case SuggestionKind.Ignore:
                return await Command.ExecuteAsync(async () =>
                {
                    var tracked = await db.Set<Transaction>().SingleAsync(u => u.Id == transactionId, cancellationToken);
                    tracked.Ignore(suggestion.RuleName is null ? null : $"Regel „{suggestion.RuleName}“");
                    await db.SaveChangesAsync(cancellationToken);
                    return tracked.Id;
                });
            case SuggestionKind.DebitReturn:
                return await AssignAsync(transactionId, [new AssignmentPartInput { ReversedPaymentId = suggestion.PaymentId }], cancellationToken);
            case SuggestionKind.Receipt:
                return await AssignAsync(transactionId, [new AssignmentPartInput { ReceiptId = suggestion.ReceiptId }], cancellationToken);
            case SuggestionKind.Expense:
                return await AssignAsync(transactionId,
                [
                    new AssignmentPartInput
                    {
                        CostType = suggestion.CostType,
                        PropertyId = suggestion.PropertyId,
                        UnitId = suggestion.UnitId,
                        Allocable = suggestion.Allocable,
                    },
                ], cancellationToken);
            default:
                return await AssignAsync(transactionId, suggestion.Parts
                    .Select(p => new AssignmentPartInput { LeaseId = suggestion.LeaseId, ChargeId = p.ChargeId, Amount = suggestion.Parts.Count == 1 ? null : p.Amount })
                    .ToList(), cancellationToken);
        }
    }

    public Task<Result> UnassignAsync(Guid transactionId, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var transaction = await db.Set<Transaction>().SingleOrDefaultAsync(u => u.Id == transactionId, cancellationToken) ?? throw new NotFoundException();
            transaction.ReleaseAssignment();

            var assignments = await db.Set<TransactionAssignment>().Where(a => a.TransactionId == transactionId).ToListAsync(cancellationToken);
            var paymentIds = assignments.Where(a => a.PaymentId is not null).Select(a => a.PaymentId!.Value).ToList();
            if (await db.Set<Payment>().AnyAsync(z => z.ReversesPaymentId != null && paymentIds.Contains(z.ReversesPaymentId.Value), cancellationToken))
            {
                throw new RuleViolationException("Die Zahlung dieses Umsatzes wurde durch eine Rücklastschrift storniert. Machen Sie zuerst die Zuordnung der Rücklastschrift rückgängig.");
            }

            var feeIds = assignments.Where(a => a.ChargeId is not null).Select(a => a.ChargeId!.Value).ToList();
            foreach (var fee in await db.Set<Charge>().Where(s => feeIds.Contains(s.Id)).ToListAsync(cancellationToken))
            {
                db.Remove(fee);
            }

            foreach (var payment in await db.Set<Payment>().Where(z => paymentIds.Contains(z.Id)).ToListAsync(cancellationToken))
            {
                db.Remove(payment);
            }

            var receiptIds = assignments.Where(a => a.ReceiptId is not null).Select(a => a.ReceiptId!.Value).Distinct().ToList();
            var receipts = await db.Set<Receipt>().Include(b => b.Items).Include(b => b.Files).AsSplitQuery()
                .Where(b => receiptIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, cancellationToken);
            foreach (var assignment in assignments.Where(a => a.CostItemId is not null))
            {
                receipts.GetValueOrDefault(assignment.ReceiptId!.Value)?.RemoveCostItem(assignment.CostItemId!.Value);
            }

            // Without one of its instalments a receipt is no longer paid, even if another transaction had set the date. A date entered by hand stays.
            var paidBy = await (from a in db.Set<TransactionAssignment>().AsNoTracking()
                                join t in db.Set<Transaction>() on a.TransactionId equals t.Id
                                where a.PaidOnSet && a.ReceiptId != null && receiptIds.Contains(a.ReceiptId.Value)
                                select new { ReceiptId = a.ReceiptId!.Value, t.BookingDate }).ToListAsync(cancellationToken);
            foreach (var receipt in receipts.Values.Where(r => paidBy.Any(p => p.ReceiptId == r.Id && p.BookingDate == r.PaidOn)))
            {
                receipt.PaidOn = null;
            }

            // A receipt created only for this transaction disappears with it, unless files were added in the meantime.
            foreach (var receipt in assignments.Where(a => a.ReceiptCreated).Select(a => receipts.GetValueOrDefault(a.ReceiptId!.Value)).OfType<Receipt>().Distinct())
            {
                if (receipt.Items.Count == 0 && receipt.Files.Count == 0)
                {
                    db.Remove(receipt);
                }
            }

            // Repayments first: they have to go before the receipt of the deposit they paid back.
            var depositIds = assignments.Where(a => a.DepositEntryId is not null).Select(a => a.DepositEntryId!.Value).ToList();
            var entries = await db.Set<DepositEntry>().AsNoTracking().Where(e => depositIds.Contains(e.Id)).ToListAsync(cancellationToken);
            foreach (var entry in entries.OrderBy(e => e.Kind == DepositEntryKind.Received))
            {
                await deposits.RemoveAsync(entry.Id, cancellationToken);
            }

            foreach (var assignment in assignments)
            {
                db.Remove(assignment);
            }

            await db.SaveChangesAsync(cancellationToken);
            return transaction.Id;
        });

    public async Task<IReadOnlyList<string>> UnassignImpactAsync(Guid transactionId, CancellationToken cancellationToken = default)
    {
        var assignments = await db.Set<TransactionAssignment>().AsNoTracking().Where(a => a.TransactionId == transactionId).ToListAsync(cancellationToken);
        var impact = new List<string>();
        var paymentIds = assignments.Where(a => a.PaymentId is not null).Select(a => a.PaymentId!.Value).ToList();
        var depositIds = assignments.Where(a => a.DepositEntryId is not null).Select(a => a.DepositEntryId!.Value).ToList();
        var payments = await db.Set<Payment>().AsNoTracking()
            .Where(z => paymentIds.Contains(z.Id) || (z.DepositEntryId != null && depositIds.Contains(z.DepositEntryId.Value))).ToListAsync(cancellationToken);
        var itemIds = assignments.Where(a => a.CostItemId is not null).Select(a => a.CostItemId!.Value).ToList();

        // Paying a receipt decides when its costs are exported, although the transaction did not create them.
        var paidReceiptIds = assignments.Where(a => a.ReceiptId is not null && a.CostItemId is null).Select(a => a.ReceiptId!.Value).ToList();
        var paidItemIds = await db.Set<CostItem>().AsNoTracking().Where(c => paidReceiptIds.Contains(c.ReceiptId)).Select(c => c.Id).ToListAsync(cancellationToken);

        // DATEV: the export keys are bound to the payment (and claim) or the cost item; after a new assignment they would be exported a second time.
        var keys = await db.Set<DatevExportedItem>().AsNoTracking().Select(k => k.SourceKey).ToListAsync(cancellationToken);
        var exported = payments.Count(z => keys.Any(k => k.StartsWith($"payment:{z.Id}:", StringComparison.Ordinal) || k.StartsWith($"return:{z.Id}:", StringComparison.Ordinal) || k == $"payout:{z.Id}"))
            + itemIds.Concat(paidItemIds).Distinct().Count(id => keys.Contains($"cost:{id}"));
        if (exported > 0)
        {
            impact.Add($"{exported} Buchung(en) stehen schon in einem DATEV-Export. Ändert sich durch das Rückgängigmachen oder eine neue Zuordnung etwas, enthält der nächste Export des Zeitraums eine Stornobuchung und den neuen Stand.");
        }

        // Dunning: a letter already sent was calculated with the payment.
        foreach (var leaseId in payments.Select(z => z.LeaseId).Distinct())
        {
            var earliest = payments.Where(z => z.LeaseId == leaseId).Min(z => z.Date);
            var dunnings = await db.Set<Dunning>().AsNoTracking().Where(d => d.LeaseId == leaseId && d.Status == DunningStatus.Issued && d.DecidedOn >= earliest).ToListAsync(cancellationToken);
            if (dunnings.Count > 0)
            {
                var text = (await LeaseTextsAsync([leaseId], cancellationToken)).GetValueOrDefault(leaseId, "?");
                impact.Add($"Für {text} wurde nach der Zahlung schon gemahnt (zuletzt am {dunnings.Max(d => d.DecidedOn)!.Value.ToString("dd.MM.yyyy", German)}). Die Forderung wird wieder offen, die Mahnung bleibt unverändert.");
            }
        }

        // Statements: released statements of the property that cover the billing period of a cost item.
        if (itemIds.Count > 0)
        {
            var items = await db.Set<CostItem>().AsNoTracking().Where(c => itemIds.Contains(c.Id)).ToListAsync(cancellationToken);
            var propertyIds = items.Select(c => c.PropertyId).Distinct().ToList();
            var statements = await db.Set<BillingStatement>().AsNoTracking().Where(s => propertyIds.Contains(s.PropertyId)).ToListAsync(cancellationToken);
            var superseded = statements.Where(s => s.SupersedesId is not null).Select(s => s.SupersedesId!.Value).ToHashSet();
            var affected = statements.Where(s => !superseded.Contains(s.Id) && items.Any(c => c.PropertyId == s.PropertyId && c.BillingPeriod.Overlaps(s.BillingPeriod))).ToList();
            if (affected.Count > 0)
            {
                impact.Add($"Die Kostenposition(en) gehören zum Zeitraum einer freigegebenen Abrechnung ({string.Join(", ", affected.Select(s => s.BillingPeriod.ToString()))}). Deren Daten ändern sich, die Abrechnung wird nicht automatisch überholt.");
            }
        }

        return impact;
    }

    public async Task<IReadOnlyList<AssignmentView>> AssignmentsAsync(Guid transactionId, CancellationToken cancellationToken = default)
    {
        var assignments = await db.Set<TransactionAssignment>().AsNoTracking().Where(a => a.TransactionId == transactionId)
            // The parts of a split are saved together (same time): the larger one first, the id only as the last tie-breaker.
            .OrderBy(a => a.CreatedAt).ThenByDescending(a => Math.Abs(a.Amount)).ThenBy(a => a.Id).ToListAsync(cancellationToken);
        if (assignments.Count == 0)
        {
            return [];
        }

        var paymentIds = assignments.Where(a => a.PaymentId is not null).Select(a => a.PaymentId!.Value).ToList();
        var payments = await db.Set<Payment>().AsNoTracking().Where(z => paymentIds.Contains(z.Id)).ToDictionaryAsync(z => z.Id, cancellationToken);
        var leaseIds = payments.Values.Select(z => z.LeaseId).Distinct().ToList();
        var leases = await LeaseTextsAsync(leaseIds, cancellationToken);
        var reversedIds = payments.Values.Where(z => z.ReversesPaymentId is not null).Select(z => z.ReversesPaymentId!.Value).ToList();
        var reversed = await db.Set<Payment>().AsNoTracking().Where(z => reversedIds.Contains(z.Id)).ToDictionaryAsync(z => z.Id, cancellationToken);
        var feeIds = assignments.Where(a => a.ChargeId is not null).Select(a => a.ChargeId!.Value).ToList();
        var feeCharges = await db.Set<Charge>().AsNoTracking().Where(s => feeIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Amount, cancellationToken);
        var chargeIds = payments.Values.Where(z => z.ChargeId is not null).Select(z => z.ChargeId!.Value).ToList();
        var charges = await db.Set<Charge>().AsNoTracking().Where(s => chargeIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, cancellationToken);

        var receiptIds = assignments.Where(a => a.ReceiptId is not null).Select(a => a.ReceiptId!.Value).Distinct().ToList();
        var receipts = await db.Set<Receipt>().AsNoTracking().Include(b => b.Items).Include(b => b.Files).AsSplitQuery()
            .Where(b => receiptIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, cancellationToken);
        var properties = await db.Set<Property>().AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Name, cancellationToken);
        var loanIds = assignments.Where(a => a.LoanId is not null).Select(a => a.LoanId!.Value).Distinct().ToList();
        var loans = await db.Set<Loan>().AsNoTracking().Where(d => loanIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken);

        var depositIds = assignments.Where(a => a.DepositEntryId is not null).Select(a => a.DepositEntryId!.Value).ToList();
        var depositEntries = await db.Set<DepositEntry>().AsNoTracking().Where(e => depositIds.Contains(e.Id)).ToDictionaryAsync(e => e.Id, cancellationToken);
        var depositTexts = await LeaseTextsAsync([.. depositEntries.Values.Select(e => e.LeaseId).Distinct()], cancellationToken);

        var result = new List<AssignmentView>();
        foreach (var a in assignments)
        {
            if (a.DepositEntryId is { } depositId && depositEntries.TryGetValue(depositId, out var deposit))
            {
                result.Add(new AssignmentView(a.Id, a.Amount, "Kaution", depositTexts.GetValueOrDefault(deposit.LeaseId, "?"),
                    deposit.Kind == DepositEntryKind.Refund ? "Rückzahlung der Kaution" : "Eingang der Kaution", $"/verwaltung/vertraege/{deposit.LeaseId}#deposit", false));
            }
            else if (a.PaymentId is { } paymentId && payments.TryGetValue(paymentId, out var payment))
            {
                var detail = payment.ReversesPaymentId is { } reversedId
                    ? $"storniert die Zahlung vom {(reversed.TryGetValue(reversedId, out var original) ? $"{original.Date.ToString("dd.MM.yyyy", German)} über {Money(original.Amount)}" : "?")}"
                        + (a.ChargeId is { } feeId && feeCharges.TryGetValue(feeId, out var fee) ? $", Gebühr {Money(fee)} als Forderung gebucht" : "")
                    : payment.ChargeId is { } chargeId && charges.TryGetValue(chargeId, out var charge) ? $"auf Forderung „{charge}“" : "Verrechnung nach Reihenfolge";
                result.Add(new AssignmentView(a.Id, a.Amount, payment.IsReversal ? "Rücklastschrift" : payment.Amount < 0 ? "Auszahlung" : "Zahlung", leases.GetValueOrDefault(payment.LeaseId, "?"),
                    detail, $"/verwaltung/vertraege/{payment.LeaseId}/konto", false));
            }
            else if (a.ReceiptId is { } receiptId && receipts.TryGetValue(receiptId, out var receipt) && receipt.Items.FirstOrDefault(p => p.Id == a.CostItemId) is { } item)
            {
                result.Add(new AssignmentView(a.Id, a.Amount, "Kostenposition",
                    $"{CostTypes.Find(item.CostType)?.Name ?? item.CostType}, {properties.GetValueOrDefault(item.PropertyId, "?")}",
                    $"{(item.Allocable ? "umlagefähig" : "nicht umlagefähig")}, Zeitraum {item.BillingPeriod}",
                    $"/verwaltung/belege/{receipt.Id}", receipt.Files.Count == 0));
            }
            else if (a.CostItemId is null && a.ReceiptId is { } paidId && receipts.TryGetValue(paidId, out var paid))
            {
                result.Add(new AssignmentView(a.Id, a.Amount, "Rechnung bezahlt", ReceiptText(paid),
                    paid.IsFullyAllocated ? "Kosten stehen schon im Beleg" : "Kosten im Beleg noch nicht vollständig aufgeteilt", $"/verwaltung/belege/{paid.Id}", paid.Files.Count == 0));
            }
            else if (a.LoanId is { } loanId && loans.TryGetValue(loanId, out var loan))
            {
                var interest = a.LoanInterest ?? 0m;
                result.Add(new AssignmentView(a.Id, a.Amount, "Darlehensrate", $"{loan.Bank}{(string.IsNullOrWhiteSpace(loan.LoanNumber) ? "" : $" ({loan.LoanNumber})")}, {properties.GetValueOrDefault(loan.PropertyId, "?")}",
                    $"Zinsen {Money(interest)}, Tilgung {Money(-a.Amount - interest)}", $"/verwaltung/finanzen/darlehen/{loan.Id}", false));
            }
            else
            {
                result.Add(new AssignmentView(a.Id, a.Amount, "Zuordnung", "gelöscht", null, null, false));
            }
        }

        return result;
    }

    public async Task<AssignmentOptions> OptionsAsync(CancellationToken cancellationToken = default)
    {
        var leaseData = await LoadLeasesAsync(cancellationToken);
        var leases = leaseData.Descriptions.OrderBy(d => d.Value, StringComparer.CurrentCulture).Select(d => new LeaseOption(d.Key, d.Value)).ToList();
        var charges = leaseData.OpenCharges.SelectMany(l => l.Value.Select(c => new ChargeOption(c.ChargeId, l.Key,
            $"{leaseData.Descriptions[l.Key]} · {c.Name} · fällig {c.Due.ToString("dd.MM.yyyy", German)} · offen {Money(c.Open)}", c.Open)))
            .OrderBy(c => c.Text, StringComparer.CurrentCulture).ToList();
        var properties = await db.Set<Property>().AsNoTracking().OrderBy(o => o.Name).Select(o => new ReferenceOption(o.Id, o.Name)).ToListAsync(cancellationToken);
        var units = await db.Set<Unit>().AsNoTracking().Join(db.Set<Property>(), e => e.PropertyId, o => o.Id, (e, o) => new { e.Id, e.Name, Property = o.Name })
            .OrderBy(e => e.Property).ThenBy(e => e.Name).ToListAsync(cancellationToken);
        // Filter for open receipts first, then limit: fully distributed receipts must not take up places.
        var receipts = (await db.Set<Receipt>().AsNoTracking().Include(b => b.Items)
                .Where(b => b.Gross > 0 && b.Gross > b.Items.Sum(p => p.Amount))
                .OrderByDescending(b => b.InvoiceDate).Take(300).ToListAsync(cancellationToken))
            .Select(b => new ReceiptOption(b.Id, $"{b.SupplierName ?? "Beleg"} · {Money(b.Gross)} vom {b.InvoiceDate.ToString("dd.MM.yyyy", German)} · offen {Money(b.Gross - b.Allocated)}", b.Gross - b.Allocated))
            .ToList();
        // Fully distributed receipts can still be paid; they are limited on their own, the unpaid ones first.
        receipts.AddRange((await UnpaidReceipts().Where(r => r.Receipt.Gross == r.Allocated)
                .OrderBy(r => r.Receipt.PaidOn != null).ThenByDescending(r => r.Receipt.InvoiceDate).Take(300).ToListAsync(cancellationToken))
            .Select(r => new ReceiptOption(r.Receipt.Id, $"{ReceiptText(r.Receipt)} · nur bezahlen, offen {Money(r.Receipt.Gross + r.Linked)}", r.Receipt.Gross + r.Linked, true)));
        var loanOptions = await (from d in db.Set<Loan>().AsNoTracking()
                                 join o in db.Set<Property>().AsNoTracking() on d.PropertyId equals o.Id
                                 orderby o.Name, d.Bank
                                 select new { d.Id, d.Bank, d.LoanNumber, Property = o.Name }).ToListAsync(cancellationToken);
        var alreadyReversed = await db.Set<Payment>().AsNoTracking().Where(z => z.ReversesPaymentId != null).Select(z => z.ReversesPaymentId!.Value).ToListAsync(cancellationToken);
        var recent = await db.Set<Payment>().AsNoTracking().Where(z => z.Amount > 0 && z.Origin != PaymentOrigin.Deposit && z.ReversesPaymentId == null && !alreadyReversed.Contains(z.Id))
            .OrderByDescending(z => z.Date).ThenByDescending(z => z.Id).Take(200).ToListAsync(cancellationToken);
        var recentTexts = await LeaseTextsAsync([.. recent.Select(z => z.LeaseId).Distinct()], cancellationToken);
        var reversible = recent.Select(z => new ReversiblePaymentOption(z.Id, z.LeaseId,
            $"{recentTexts.GetValueOrDefault(z.LeaseId, "?")} · {Money(z.Amount)} vom {z.Date.ToString("dd.MM.yyyy", German)}", z.Amount)).ToList();
        var depositOptions = new List<DepositOption>();
        if (modules.IsOptionEnabled(AppOption.LeaseDeposit))
        {
            var entries = (await db.Set<DepositEntry>().AsNoTracking().ToListAsync(cancellationToken)).ToLookup(e => e.LeaseId);
            var agreed = (await db.Set<Lease>().AsNoTracking().Where(v => v.Deposit > 0).Select(v => v.Id).ToListAsync(cancellationToken)).ToHashSet();
            depositOptions = leases.Where(l => agreed.Contains(l.Id) || entries.Contains(l.Id))
                .Select(l => (Lease: l, DepositAccount.Of(null, entries[l.Id]).Balance))
                .Select(d => new DepositOption(d.Lease.Id, $"Kaution: {d.Lease.Text} · Bestand {Money(d.Balance)}", d.Balance))
                .ToList();
        }

        return new AssignmentOptions(leases, charges, properties, units.Select(e => new ReferenceOption(e.Id, $"{e.Name} ({e.Property})")).ToList(), receipts)
        {
            ReversiblePayments = reversible,
            Deposits = depositOptions,
            Loans = loanOptions.Select(d => new LoanOption(d.Id, $"{d.Bank}{(string.IsNullOrWhiteSpace(d.LoanNumber) ? "" : $" ({d.LoanNumber})")} · {d.Property}")).ToList(),
        };
    }

    private async Task AddReturnAsync(Transaction transaction, AssignmentPartInput part, decimal amount, CancellationToken cancellationToken)
    {
        if (amount >= 0)
        {
            throw new RuleViolationException("Nur ein Ausgang (die Rückbuchung der Bank) lässt sich als Rücklastschrift zuordnen.");
        }

        var original = await db.Set<Payment>().AsNoTracking().SingleOrDefaultAsync(z => z.Id == part.ReversedPaymentId, cancellationToken)
            ?? throw new RuleViolationException("Die zu stornierende Zahlung wurde nicht gefunden.");
        if (await db.Set<Payment>().AnyAsync(z => z.ReversesPaymentId == original.Id, cancellationToken))
        {
            throw new RuleViolationException("Diese Zahlung wurde schon durch eine Rücklastschrift storniert.");
        }

        if (original.Origin == PaymentOrigin.Deposit)
        {
            throw new RuleViolationException("Eine Buchung aus der Kaution lässt sich nicht als Rücklastschrift stornieren.");
        }

        var returned = -amount;
        if (original.Amount <= 0 || original.IsReversal)
        {
            throw new RuleViolationException("Nur eine eingegangene Zahlung lässt sich durch eine Rücklastschrift stornieren.");
        }

        if (returned < original.Amount)
        {
            throw new RuleViolationException($"Die Rückbuchung ({Money(returned)}) ist kleiner als die Zahlung ({Money(original.Amount)}). Teilrückbuchungen lassen sich nicht zuordnen.");
        }

        var fee = part.ReturnFee ?? returned - original.Amount;
        if (fee < 0 || decimal.Round(fee, 2) != fee)
        {
            throw new RuleViolationException("Die Rücklastschriftgebühr darf nicht negativ sein und höchstens zwei Nachkommastellen haben.");
        }

        var date = transaction.ValueDate ?? transaction.BookingDate;
        var reversal = Payment.ReversalOf(original, date);
        var purpose = string.IsNullOrWhiteSpace(part.Note) ? transaction.Purpose : $"{part.Note.Trim()} ({transaction.Purpose})";
        reversal.Purpose = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Length > 500 ? purpose[..500] : purpose;
        db.Add(reversal);
        var assignment = new TransactionAssignment(transaction.Id, amount) { PaymentId = reversal.Id };
        if (fee > 0)
        {
            var charge = new Charge(original.LeaseId, ChargeType.ReturnedDebitFee, date, fee, "Rücklastschriftgebühr")
            {
                Note = $"Rücklastschrift der Zahlung vom {original.Date:dd.MM.yyyy} über {Money(original.Amount)}.",
            };
            db.Add(charge);
            assignment.ChargeId = charge.Id;
        }

        db.Add(assignment);
    }

    private async Task AddLoanInstalmentAsync(Transaction transaction, AssignmentPartInput part, decimal amount, CancellationToken cancellationToken)
    {
        if (amount >= 0)
        {
            throw new RuleViolationException("Nur Ausgänge lassen sich als Darlehensrate buchen.");
        }

        var loan = await db.Set<Loan>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == part.LoanId, cancellationToken)
            ?? throw new RuleViolationException("Das Darlehen wurde nicht gefunden.");
        var extras = await db.Set<LoanExtraPayment>().AsNoTracking().Where(s => s.LoanId == loan.Id).ToListAsync(cancellationToken);
        var interest = part.LoanInterest
            ?? LoanCalculator.InterestAround(LoanCalculator.Calculate(loan.ToCalculation(), extras.Select(s => s.ToCalculation()).ToList()), transaction.BookingDate)
            ?? throw new RuleViolationException("Für dieses Datum gibt es im Tilgungsplan keine Rate. Bitte den Zinsanteil der Rate selbst angeben.");
        if (interest < 0 || interest > -amount)
        {
            throw new RuleViolationException($"Der Zinsanteil muss zwischen 0 und {Money(-amount)} liegen.");
        }

        db.Add(new TransactionAssignment(transaction.Id, amount) { LoanId = loan.Id, LoanInterest = interest });
    }

    private async Task AddPaymentAsync(Transaction transaction, AssignmentPartInput part, decimal amount, CancellationToken cancellationToken)
    {
        var leaseId = part.LeaseId;
        if (part.ChargeId is { } chargeId)
        {
            if (amount < 0)
            {
                throw new RuleViolationException("Eine Auszahlung kann nicht auf eine Forderung gebucht werden.");
            }

            var charge = await db.Set<Charge>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == chargeId, cancellationToken)
                ?? throw new RuleViolationException("Die gewählte Forderung wurde nicht gefunden.");
            if (charge.Amount <= 0)
            {
                throw new RuleViolationException("Gutschriften lassen sich nicht als Zahlungsbestimmung wählen.");
            }

            if (leaseId is { } given && given != charge.LeaseId)
            {
                throw new RuleViolationException("Die Forderung gehört zu einem anderen Mietverhältnis.");
            }

            leaseId = charge.LeaseId;
            if (charge.Kind == ChargeType.Deposit)
            {
                // Money for the deposit claim is deposit: it is recorded in the deposit account, which settles the claim.
                await AddDepositAsync(transaction, charge.LeaseId, charge.Id, part.Note, amount, cancellationToken);
                return;
            }
        }

        var lease = leaseId ?? throw new RuleViolationException(amount > 0
            ? "Bitte ein Mietverhältnis oder eine Forderung wählen."
            : "Bitte eine Kostenart und ein Objekt, ein Darlehen oder für eine Auszahlung ein Mietverhältnis wählen.");
        if (!await db.Set<Lease>().AnyAsync(v => v.Id == lease, cancellationToken))
        {
            throw new RuleViolationException("Das Mietverhältnis wurde nicht gefunden.");
        }

        // The internal note stays apart from the purpose: the purpose is visible to the tenant in the portal and the statements.
        var purpose = transaction.Purpose;
        var note = part.Note?.Trim();
        var payment = new Payment(lease, transaction.ValueDate ?? transaction.BookingDate, amount, PaymentOrigin.Bank)
        {
            Purpose = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Length > 500 ? purpose[..500] : purpose,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Length > 500 ? note[..500] : note,
            ChargeId = part.ChargeId,
        };
        db.Add(payment);
        db.Add(new TransactionAssignment(transaction.Id, amount) { PaymentId = payment.Id });
    }

    private async Task AddDepositAsync(Transaction transaction, Guid leaseId, Guid? chargeId, string? note, decimal amount, CancellationToken cancellationToken)
    {
        if (!await db.Set<Lease>().AnyAsync(v => v.Id == leaseId, cancellationToken))
        {
            throw new RuleViolationException("Das Mietverhältnis wurde nicht gefunden.");
        }

        var input = new DepositEntryInput
        {
            Kind = amount > 0 ? DepositEntryKind.Received : DepositEntryKind.Refund,
            Date = transaction.ValueDate ?? transaction.BookingDate,
            Amount = Math.Abs(amount),
            Note = string.IsNullOrWhiteSpace(note) ? "Bankumsatz" : note.Trim(),
            ChargeId = chargeId,
        };
        var entry = await deposits.BookAsync(leaseId, input, transaction.Id, cancellationToken);
        db.Add(new TransactionAssignment(transaction.Id, amount) { DepositEntryId = entry.Id });
    }

    private async Task AddCostsAsync(Transaction transaction, List<(int Index, AssignmentPartInput Part, decimal Amount)> costs, CancellationToken cancellationToken)
    {
        if (costs.Count == 0)
        {
            return;
        }

        var existing = new Dictionary<Guid, Receipt>();
        var linked = new Dictionary<Guid, decimal>();
        Receipt? created = null;
        foreach (var (index, part, amount) in costs)
        {
            try
            {
                Receipt receipt;
                var isNew = false;
                if (part.ReceiptId is { } receiptId)
                {
                    if (!existing.TryGetValue(receiptId, out var found))
                    {
                        found = await db.Set<Receipt>().Include(b => b.Items).Include(b => b.Files).AsSplitQuery().SingleOrDefaultAsync(b => b.Id == receiptId, cancellationToken)
                            ?? throw new RuleViolationException("Der gewählte Beleg wurde nicht gefunden.");
                        existing[receiptId] = found;
                        linked[receiptId] = -await db.Set<TransactionAssignment>().Where(a => a.ReceiptId == receiptId).SumAsync(a => a.Amount, cancellationToken);
                    }

                    receipt = found;
                    if (part.IsReceiptPayment)
                    {
                        var open = receipt.Gross - linked[receiptId];
                        if (amount <= 0 || receipt.Gross <= 0)
                        {
                            throw new RuleViolationException("Nur ein Ausgang kann eine Rechnung bezahlen. Für eine Gutschrift bitte Kostenart und Objekt wählen.");
                        }

                        if (amount > open)
                        {
                            throw new RuleViolationException($"Der Betrag übersteigt die Rechnung: Offen sind noch {Money(open)}.");
                        }
                    }

                    linked[receiptId] += amount;
                }
                else
                {
                    // One new receipt for all parts without an existing receipt; it carries the whole amount of these parts.
                    if (created is null)
                    {
                        var gross = costs.Where(c => c.Part.ReceiptId is null).Sum(c => c.Amount);
                        created = NewReceipt(transaction, gross);
                        db.Add(created);
                    }

                    receipt = created;
                    isNew = true;
                }

                var item = part.IsReceiptPayment ? null : await AddCostItemAsync(receipt, part, amount, transaction, cancellationToken);
                // Instalments: the receipt counts as paid only when the transactions, or the cost items booked with them, cover the whole gross amount.
                var covered = (item is not null && receipt.IsFullyAllocated) || linked.GetValueOrDefault(receipt.Id) == receipt.Gross;
                var paidOnSet = !isNew && receipt.PaidOn is null && covered;
                if (paidOnSet)
                {
                    receipt.PaidOn = transaction.BookingDate;
                }

                db.Add(new TransactionAssignment(transaction.Id, -amount) { ReceiptId = receipt.Id, CostItemId = item?.Id, ReceiptCreated = isNew, PaidOnSet = paidOnSet });
            }
            catch (RuleViolationException ex) when (costs.Count > 1 || index > 0)
            {
                throw new RuleViolationException($"Zeile {index + 1}: {ex.Message}");
            }
        }
    }

    private async Task<CostItem> AddCostItemAsync(Receipt receipt, AssignmentPartInput part, decimal amount, Transaction transaction, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(part.CostType))
        {
            throw new RuleViolationException("Bitte die Kostenart wählen.");
        }

        var propertyId = part.PropertyId ?? throw new RuleViolationException("Bitte das Objekt wählen.");
        if (!await db.Set<Property>().AnyAsync(o => o.Id == propertyId, cancellationToken))
        {
            throw new RuleViolationException("Das Objekt wurde nicht gefunden.");
        }

        if (part.UnitId is { } unit && !await db.Set<Unit>().AnyAsync(e => e.Id == unit && e.PropertyId == propertyId, cancellationToken))
        {
            throw new RuleViolationException("Die Einheit gehört nicht zum gewählten Objekt.");
        }

        // Default: service period of the receipt, otherwise the calendar year of the invoice (an invoice of December paid in January
        // belongs to the old year); for a new receipt the invoice date is the booking date.
        var from = part.From ?? receipt.ServiceFrom ?? new DateOnly(receipt.InvoiceDate.Year, 1, 1);
        var to = part.To ?? (part.From is null ? receipt.ServiceTo : null) ?? new DateOnly(from.Year, 12, 31);
        if (to < from)
        {
            throw new RuleViolationException("Der Abrechnungszeitraum endet vor seinem Beginn.");
        }

        var item = receipt.AddCostItem(part.CostType, amount, propertyId, new Period(from, to), part.Allocable);
        item.UnitId = part.UnitId;
        item.Note = string.IsNullOrWhiteSpace(part.Note) ? null : part.Note.Trim();
        return item;
    }

    private static Receipt NewReceipt(Transaction transaction, decimal gross)
    {
        var supplier = string.IsNullOrWhiteSpace(transaction.CounterpartyName) ? "Unbekannt" : transaction.CounterpartyName.Trim();
        var note = $"Aus Bankumsatz vom {transaction.BookingDate.ToString("dd.MM.yyyy", German)}: {transaction.Purpose}";
        var receipt = new Receipt(transaction.BookingDate, gross)
        {
            SupplierName = supplier.Length > 200 ? supplier[..200] : supplier,
            PaidOn = transaction.BookingDate,
            Note = note.Length > 2000 ? note[..2000] : note,
        };
        receipt.Validate();
        return receipt;
    }

    private async Task<(IReadOnlyList<MatchSuggestion>, AssignmentContext)> SuggestionsAsync(Transaction transaction, CancellationToken cancellationToken)
    {
        var context = await LoadAsync(cancellationToken);
        return (PaymentMatcher.Suggest(Input(transaction, context), context.Match), context);
    }

    private static MatchInput Input(Transaction u, AssignmentContext context) =>
        new(u.BookingDate, u.Amount, u.CounterpartyName, u.CounterpartyIban, u.Purpose, context.DefaultProperties.GetValueOrDefault(u.BankAccountId));

    private static SuggestionView View(MatchSuggestion s, Transaction u, AssignmentContext context)
    {
        switch (s.Kind)
        {
            case SuggestionKind.Ignore:
                return new SuggestionView(s.Kind, s.Score, s.Confidence, s.Reasons, "Ignorieren (privat)", []);
            case SuggestionKind.DebitReturn:
                return new SuggestionView(s.Kind, s.Score, s.Confidence, s.Reasons, "Rücklastschrift: " + context.Leases.GetValueOrDefault(s.LeaseId ?? Guid.Empty, "?"), []);
            case SuggestionKind.Receipt:
                return new SuggestionView(s.Kind, s.Score, s.Confidence, s.Reasons, "Rechnung bezahlt: " + (context.Match.Receipts?.FirstOrDefault(r => r.ReceiptId == s.ReceiptId)?.Text ?? "?"), []);
            case SuggestionKind.Expense:
                var costType = CostTypes.Find(s.CostType ?? "")?.Name ?? s.CostType ?? "?";
                var property = s.PropertyId is { } p ? context.Properties.GetValueOrDefault(p, "?") : "Objekt noch wählen";
                return new SuggestionView(s.Kind, s.Score, s.Confidence, s.Reasons, $"{costType} · {property}", [new SuggestionPartView(costType, Math.Abs(u.Amount))]);
            default:
                return new SuggestionView(s.Kind, s.Score, s.Confidence, s.Reasons, context.Leases.GetValueOrDefault(s.LeaseId ?? Guid.Empty, "?"),
                    s.Parts.Select(p => new SuggestionPartView(p.Text, p.Amount)).ToList());
        }
    }

    private async Task<AssignmentContext> LoadAsync(CancellationToken cancellationToken)
    {
        var data = await LoadLeasesAsync(cancellationToken);
        var rules = await db.Set<MatchRule>().AsNoTracking().OrderBy(r => r.Priority).ThenBy(r => r.CreatedAt).ToListAsync(cancellationToken);
        var history = (await (from a in db.Set<TransactionAssignment>().AsNoTracking()
                              join t in db.Set<Transaction>() on a.TransactionId equals t.Id
                              join c in db.Set<CostItem>() on a.CostItemId equals c.Id
                              orderby a.CreatedAt descending
                              select new { t.CounterpartyIban, t.CounterpartyName, c.CostType, c.PropertyId, c.UnitId, c.Allocable })
                .Take(500).ToListAsync(cancellationToken))
            .Select(h => new ExpenseHistory(h.CounterpartyIban, h.CounterpartyName, h.CostType, h.PropertyId, h.UnitId, h.Allocable)).ToList();
        var defaults = (await db.Set<BankAccount>().AsNoTracking().ToListAsync(cancellationToken))
            .Where(k => k.PropertyIds.Count == 1).ToDictionary(k => k.Id, k => k.PropertyIds[0]);
        var properties = await db.Set<Property>().AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Name, cancellationToken);
        var returnable = (await db.Set<Payment>().AsNoTracking().Where(z => z.Amount > 0 && z.Origin != PaymentOrigin.Deposit && z.ReversesPaymentId == null && !db.Set<Payment>().Any(r => r.ReversesPaymentId == z.Id))
                .OrderByDescending(z => z.Date).Take(500).ToListAsync(cancellationToken))
            .Select(z => new ReversiblePayment(z.Id, z.LeaseId, z.Amount, z.Date)).ToList();
        return new AssignmentContext(new MatchContext(rules, data.Candidates, history, returnable, await OpenReceiptsAsync(cancellationToken)), data.Descriptions, defaults, properties);
    }

    /// <summary>Invoices whose amount is not covered by transactions; <c>Linked</c> is the (negative) sum of the transactions assigned so far.</summary>
    private IQueryable<ReceiptPayments> UnpaidReceipts() =>
        db.Set<Receipt>().AsNoTracking().Where(r => r.Gross > 0)
            .Select(r => new ReceiptPayments { Receipt = r, Allocated = r.Items.Sum(i => i.Amount), Linked = db.Set<TransactionAssignment>().Where(a => a.ReceiptId == r.Id).Sum(a => a.Amount) })
            .Where(r => r.Receipt.Gross + r.Linked > 0);

    /// <summary>Receipts a transaction can pay, including those with a payment date entered by hand but without a transaction.</summary>
    private async Task<List<OpenReceipt>> OpenReceiptsAsync(CancellationToken cancellationToken)
    {
        var open = await UnpaidReceipts().OrderBy(r => r.Receipt.PaidOn != null).ThenByDescending(r => r.Receipt.InvoiceDate).Take(1000).ToListAsync(cancellationToken);
        var supplierIds = open.Where(r => r.Receipt.SupplierId != null).Select(r => r.Receipt.SupplierId!.Value).Distinct().ToList();
        var suppliers = await db.Set<Person>().AsNoTracking().Include(p => p.BankDetails).Where(p => supplierIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        return open.Select(r =>
        {
            var supplier = suppliers.GetValueOrDefault(r.Receipt.SupplierId ?? Guid.Empty);
            return new OpenReceipt(r.Receipt.Id, ReceiptText(r.Receipt) + (r.Allocated == r.Receipt.Gross ? "" : " (Kosten danach im Beleg aufteilen)"),
                new[] { r.Receipt.SupplierName, supplier?.Company, supplier?.LastName }.OfType<string>().ToList(),
                supplier?.BankDetails.Select(b => b.Iban).ToList() ?? [],
                r.Receipt.InvoiceNumber, r.Receipt.InvoiceDate, r.Receipt.Gross + r.Linked, r.Receipt.PaidOn);
        }).ToList();
    }

    private async Task<LeaseData> LoadLeasesAsync(CancellationToken cancellationToken)
    {
        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Include(v => v.Components).AsSplitQuery().ToListAsync(cancellationToken);
        var personIds = leases.SelectMany(v => v.Parties.Select(p => p.PersonId)).Distinct().ToList();
        var persons = await db.Set<Person>().AsNoTracking().Include(p => p.BankDetails).Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        var charges = (await db.Set<Charge>().AsNoTracking().ToListAsync(cancellationToken)).ToLookup(s => s.LeaseId);
        var payments = (await db.Set<Payment>().AsNoTracking().ToListAsync(cancellationToken)).ToLookup(z => z.LeaseId);

        var descriptions = new Dictionary<Guid, string>();
        var openCharges = new Dictionary<Guid, List<OpenCharge>>();
        var candidates = new List<LeaseCandidate>();
        foreach (var lease in leases)
        {
            var tenants = lease.Tenant.Select(t => persons.GetValueOrDefault(t.PersonId)).OfType<Person>().ToList();
            var rentalUnit = rentalUnits.GetValueOrDefault(lease.RentalUnitId);
            var text = $"{rentalUnit?.Property ?? "?"}, {rentalUnit?.Name ?? "?"}: {string.Join(", ", tenants.Select(t => t.DisplayName))}";
            descriptions[lease.Id] = text;

            var result = TenantAccounts.Allocate(charges[lease.Id].ToList(), payments[lease.Id].ToList(), settings.Allocation);
            var open = charges[lease.Id].Where(s => s.Amount > 0 && result.Open[s.Id] > 0)
                .Select(s => new OpenCharge(s.Id, s.Kind, s.Due, s.ServiceMonth, result.Open[s.Id], s.Name))
                .OrderBy(c => c.Due).ThenBy(c => c.ChargeId).ToList();
            openCharges[lease.Id] = open;

            candidates.Add(new LeaseCandidate(
                lease.Id, text, rentalUnit?.Name ?? "", lease.Start, lease.End,
                tenants.Select(t => new TenantInfo(t.FirstName, t.LastName, t.Company, t.BankDetails.Select(b => b.Iban).ToList())).ToList(),
                lease.MonthlyRentOn, open));
        }

        return new LeaseData(candidates, descriptions, openCharges);
    }

    private async Task<Dictionary<Guid, string>> LeaseTextsAsync(List<Guid> leaseIds, CancellationToken cancellationToken)
    {
        if (leaseIds.Count == 0)
        {
            return [];
        }

        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Where(v => leaseIds.Contains(v.Id)).ToListAsync(cancellationToken);
        var personIds = leases.SelectMany(v => v.Parties.Select(p => p.PersonId)).Distinct().ToList();
        var names = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        return leases.ToDictionary(v => v.Id, v => $"{rentalUnits.GetValueOrDefault(v.RentalUnitId)?.Property ?? "?"}, {rentalUnits.GetValueOrDefault(v.RentalUnitId)?.Name ?? "?"}: {LeaseService.TenantText(v, names)}");
    }

    private static TransactionRow Row(Transaction u) =>
        new(u.Id, u.BankAccountId, u.BookingDate, u.ValueDate, u.Amount, u.CounterpartyName, u.CounterpartyIban, u.Purpose, u.BookingText,
            u.EndToEndId, u.MandateReference, u.CreditorId, u.Status, u.Note);

    private static string ReceiptText(Receipt receipt) =>
        $"{receipt.SupplierName ?? "Beleg"}{(string.IsNullOrWhiteSpace(receipt.InvoiceNumber) ? "" : $" · {receipt.InvoiceNumber}")} · {Money(receipt.Gross)} vom {receipt.InvoiceDate.ToString("dd.MM.yyyy", German)}";

    private static string Money(decimal amount) => amount.ToString("N2", German) + " €";

    private sealed class ReceiptPayments
    {
        public required Receipt Receipt { get; init; }

        public decimal Allocated { get; init; }

        public decimal Linked { get; init; }
    }

    private sealed record LeaseData(List<LeaseCandidate> Candidates, Dictionary<Guid, string> Descriptions, Dictionary<Guid, List<OpenCharge>> OpenCharges);

    private sealed record AssignmentContext(MatchContext Match, Dictionary<Guid, string> Leases, Dictionary<Guid, Guid> DefaultProperties, Dictionary<Guid, string> Properties);
}
