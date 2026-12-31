using System.Globalization;
using Elocaro.Application.Admin;
using Elocaro.Application.Audit;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Application.Payments;
using Elocaro.Domain.Common;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Payments;
using Elocaro.Infrastructure.Finance;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Payments;

/// <summary>
/// Collects the open monthly rents of the leases paid by direct debit from the tenant accounts and builds the SEPA file with <see cref="DirectDebitFile"/>.
/// The amount is what the ledger still shows as open for the rent, so nothing is collected twice that was already paid. The rents of the coming
/// months are calculated without booking them, because the pre-notification and the bank need more time than the days between the first of the month and the due date.
/// </summary>
internal sealed class DirectDebits(
    ElocaroDbContext db,
    ITenantAccounts accounts,
    ILeaseService leases,
    ILandlordProfileService profiles,
    IAccessLog accessLog,
    TimeProvider clock) : IDirectDebits
{
    /// <summary>How far ahead rents are offered.</summary>
    private const int HorizonDays = 45;

    private sealed record Item(DebitCandidate Candidate, DirectDebitMandate? Mandate);

    public async Task<IReadOnlyList<DebitCandidate>> CandidatesAsync(CancellationToken cancellationToken = default) =>
        [.. (await AllAsync(cancellationToken)).Select(i => i.Candidate)];

    public async Task<PaymentOrderResult> CreateFileAsync(IReadOnlyList<string> keys, DateOnly collectionDate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var now = clock.GetUtcNow();
        if (collectionDate <= GermanTime.Today(now))
        {
            return PaymentOrderResult.Failed("Der Einzugstag muss mindestens einen Tag in der Zukunft liegen: Die Bank braucht die Datei vor dem Einzug.");
        }

        var wanted = keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
        {
            return PaymentOrderResult.Failed("Es ist kein Einzug ausgewählt.");
        }

        var all = (await AllAsync(cancellationToken)).ToDictionary(i => i.Candidate.Key, StringComparer.Ordinal);
        var chosen = new List<Item>();
        foreach (var key in wanted)
        {
            if (!all.TryGetValue(key, out var item))
            {
                return PaymentOrderResult.Failed("Ein ausgewählter Einzug ist nicht mehr offen. Bitte die Liste neu laden.");
            }

            if (item.Candidate.Problem is { } problem)
            {
                return PaymentOrderResult.Failed($"{item.Candidate.Tenant}: {problem}");
            }

            if (item.Candidate.InFile is { } inFile)
            {
                return PaymentOrderResult.Failed($"{item.Candidate.Tenant}: Die Miete vom {item.Candidate.Due:dd.MM.yyyy} ist bereits in der Datei vom {GermanTime.Today(inFile.CreatedAt):dd.MM.yyyy}. Wurde sie nicht eingereicht, verwerfen Sie die Datei zuerst.");
            }

            if (item.Candidate.Due > collectionDate)
            {
                return PaymentOrderResult.Failed($"{item.Candidate.Tenant}: Die Miete ist erst am {item.Candidate.Due:dd.MM.yyyy} fällig, der Einzugstag liegt davor.");
            }

            chosen.Add(item);
        }

        var oneOff = chosen.Where(i => i.Mandate!.Sequence == MandateSequence.OneOff).GroupBy(i => i.Mandate!.Id).FirstOrDefault(g => g.Count() > 1);
        if (oneOff is not null)
        {
            return PaymentOrderResult.Failed($"{oneOff.First().Candidate.Tenant}: Ein Einmal-Mandat gilt nur für einen Einzug; es kann nicht für mehrere Mieten in einer Datei verwendet werden.");
        }

        var profile = await profiles.GetAsync(cancellationToken);
        if (profile is null)
        {
            return PaymentOrderResult.Failed("Das Vermieterprofil fehlt: Name, IBAN und Gläubiger-ID des Kontos, auf das eingezogen wird, stehen dort.");
        }

        var debits = chosen.Select(i => new DirectDebit(
            "ELO-" + Guid.NewGuid().ToString("N")[..24],
            i.Candidate.Amount,
            i.Mandate!.Reference,
            i.Mandate.SignedOn,
            i.Mandate.DebtorName,
            i.Mandate.DebtorIban,
            i.Mandate.DebtorBic,
            $"Miete {i.Candidate.Due.ToString("MM/yyyy", CultureInfo.InvariantCulture)} {i.Candidate.RentalUnit}",
            i.Mandate.Sequence)).ToList();
        byte[] file;
        try
        {
            file = DirectDebitFile.Build(new DirectDebitBatch(
                "ELOCARO-" + now.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), now, collectionDate, profile.Name, profile.Iban ?? "", profile.Bic, profile.CreditorId ?? "", debits));
        }
        catch (RuleViolationException ex)
        {
            return PaymentOrderResult.Failed(ex.Message);
        }

        var mandateIds = chosen.Select(i => i.Mandate!.Id).Distinct().ToList();
        foreach (var mandate in mandateIds)
        {
            await accessLog.LogAsync(nameof(DirectDebitMandate), mandate, "IBAN für Lastschriftdatei", cancellationToken);
        }

        // A mandate lapses 36 months after its last collection, so the file counts as one.
        foreach (var mandate in await db.Set<DirectDebitMandate>().Where(m => mandateIds.Contains(m.Id)).ToListAsync(cancellationToken))
        {
            mandate.RecordCollection(collectionDate);
        }

        var fileName = $"lastschriften-{collectionDate:yyyy-MM-dd}.xml";
        db.Add(new PaymentFile(PaymentFileKind.DirectDebit, collectionDate, fileName, chosen.Select(i => new PaymentFileItem(i.Candidate.Key, i.Candidate.Amount, i.Mandate!.Id))));
        await db.SaveChangesAsync(cancellationToken);

        return new PaymentOrderResult(true, [], $"lastschriften-{collectionDate:yyyy-MM-dd}.xml", file, chosen.Count, chosen.Sum(i => i.Candidate.Amount));
    }

    /// <summary>
    /// Rents of the months after the current one that fall due by <paramref name="horizon"/>, as they will be booked: less rent reductions
    /// (granted or disputed) and less what the tenant has already paid in advance.
    /// </summary>
    private static IEnumerable<(DateOnly Due, decimal Amount)> ComingRents(Lease lease, TenantAccount account, IReadOnlyList<RentReduction> reductions, DateOnly today, DateOnly horizon)
    {
        if (account.AccountingStart is not { } from)
        {
            yield break;
        }

        var credit = Math.Max(0m, -account.Balance);
        for (var month = new DateOnly(today.Year, today.Month, 1).AddMonths(1); month <= horizon; month = month.AddMonths(1))
        {
            var due = ChargeCalculation.DueDate(lease, month);
            if (due > horizon || ChargeCalculation.Bounds(lease, month.Year, month.Month, from) is not { } active)
            {
                continue;
            }

            var rent = ChargeCalculation.Month(lease, month.Year, month.Month, from).Sum(i => i.Amount);
            var owed = Math.Max(0m, rent - reductions.Where(r => r.Grants || r.IsDisputed).Sum(r => r.AmountFor(month, rent, active)));
            var prepaid = Math.Min(credit, owed);
            credit -= prepaid;
            yield return (due, owed - prepaid);
        }
    }

    private async Task<List<Item>> AllAsync(CancellationToken cancellationToken)
    {
        var today = GermanTime.Today(clock.GetUtcNow());
        var horizon = today.AddDays(HorizonDays);
        var mandates = await db.Set<DirectDebitMandate>().AsNoTracking().ToListAsync(cancellationToken);
        var debitLeases = await db.Set<Lease>().AsNoTracking().Where(l => l.PaymentMethod == PaymentMethod.DirectDebit).Select(l => l.Id).ToListAsync(cancellationToken);
        var leaseIds = debitLeases.Concat(mandates.Where(m => m.IsActiveOn(horizon) || m.IsActiveOn(today)).Select(m => m.LeaseId)).Distinct().ToList();
        var names = (await leases.ListAsync(false, cancellationToken)).ToDictionary(l => l.Id);
        var inFiles = await PaymentFiles.ActiveAsync(db, PaymentFileKind.DirectDebit, cancellationToken);
        var terms = await db.Set<Lease>().AsNoTracking().Include(l => l.Components).Where(l => leaseIds.Contains(l.Id)).ToDictionaryAsync(l => l.Id, cancellationToken);
        var charges = (await db.Set<Charge>().AsNoTracking().Where(c => c.Kind == ChargeType.Rent && leaseIds.Contains(c.LeaseId)).ToListAsync(cancellationToken)).ToLookup(c => c.LeaseId);
        var reductions = (await db.Set<RentReduction>().AsNoTracking().Where(r => leaseIds.Contains(r.LeaseId)).ToListAsync(cancellationToken)).ToLookup(r => r.LeaseId);
        var result = new List<Item>();
        foreach (var leaseId in leaseIds)
        {
            if (!names.TryGetValue(leaseId, out var lease) || await accounts.GetAsync(leaseId, cancellationToken) is not { } account)
            {
                continue;
            }

            // A disputed rent reduction is withheld on purpose: it is neither dunned nor collected.
            var openOf = account.Entries.Where(e => e.EntryType == EntryType.Charge && e.Open is > 0m).ToDictionary(e => e.Id, e => e.Open!.Value);
            var disputed = DisputedAmounts.ByMonth(charges[leaseId], reductions[leaseId], terms[leaseId].Term, today);
            var booked = DisputedAmounts.Apply(charges[leaseId].Where(c => openOf.ContainsKey(c.Id) && c.Due <= horizon).Select(c => (c, openOf[c.Id])), disputed)
                .GroupBy(c => c.Charge.Due).Select(g => (Due: g.Key, Amount: g.Sum(c => c.Open)));
            var coming = ComingRents(terms[leaseId], account, reductions[leaseId].ToList(), today, horizon);
            foreach (var (due, amount) in booked.Concat(coming).Where(r => r.Amount > 0m).OrderBy(r => r.Due))
            {
                var mandate = mandates.Where(m => m.LeaseId == leaseId && m.IsActiveOn(due)).OrderByDescending(m => m.SignedOn).FirstOrDefault();
                var usedUp = mandate is null && mandates.Any(m => m.LeaseId == leaseId && m.IsUsedUp && m.SignedOn <= due);
                var problem = mandate is not null ? null
                    : usedUp ? "Das Einmal-Mandat wurde bereits für einen Einzug verwendet. Für einen weiteren Einzug braucht es ein neues Mandat (Geld → Bank → Lastschrift-Mandate)."
                    : "Es gibt kein gültiges SEPA-Mandat für den Fälligkeitstag, oder es ist abgelaufen: Ein Mandat verfällt 36 Monate nach dem letzten Einzug (Geld → Bank → Lastschrift-Mandate).";
                var key = $"debit:{leaseId}:{due:yyyy-MM-dd}";
                result.Add(new Item(
                    new DebitCandidate(key, leaseId, lease.Tenant, lease.RentalUnit, mandate?.Reference, amount, due, problem, PaymentFiles.FindAnyAmount(inFiles, key)), mandate));
            }
        }

        return [.. result.OrderBy(i => i.Candidate.Due).ThenBy(i => i.Candidate.Tenant, StringComparer.CurrentCultureIgnoreCase)];
    }
}
