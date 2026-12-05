using System.Globalization;
using Elocaro.Application.Leases;
using Elocaro.Domain.Common;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Finance;

internal sealed class DepositAccounting(ElocaroDbContext db) : IDepositAccounting
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public async Task<IReadOnlyList<DepositClaim>> OpenClaimsAsync(Guid leaseId, CancellationToken cancellationToken = default) =>
        (await OpenAsync(leaseId, cancellationToken)).Where(o => o.Charge.Kind != ChargeType.Deposit)
        .Select(o => new DepositClaim(o.Charge.Id, o.Charge.Name, o.Charge.Due, o.Open)).ToList();

    public async Task<IReadOnlyDictionary<Guid, DepositClaim>> SettledAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken = default)
    {
        var rows = await (from p in db.Set<Payment>().AsNoTracking()
                          where p.DepositEntryId != null && entryIds.Contains(p.DepositEntryId.Value)
                          join c in db.Set<Charge>().AsNoTracking() on p.ChargeId equals (Guid?)c.Id
                          where c.Kind != ChargeType.Deposit
                          select new { Entry = p.DepositEntryId!.Value, c.Id, c.Name, c.Due, p.Amount }).ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Entry, r => new DepositClaim(r.Id, r.Name, r.Due, r.Amount));
    }

    public async Task BookAsync(DepositEntry entry, Guid? chargeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await RemoveAsync(entry.Id, cancellationToken);
        if (entry.Kind == DepositEntryKind.Received)
        {
            // Only the deposit claims: what exceeds them stays in the deposit account and settles nothing else.
            var rest = entry.Amount;
            foreach (var (charge, open) in (await OpenAsync(entry.LeaseId, cancellationToken)).Where(o => o.Charge.Kind == ChargeType.Deposit)
                         .OrderByDescending(o => o.Charge.Id == chargeId).ThenBy(o => o.Charge.Due))
            {
                var amount = Math.Min(rest, open);
                if (amount <= 0)
                {
                    break;
                }

                Add(entry, charge, amount, "Kaution");
                rest -= amount;
            }
        }
        else if (entry.Kind == DepositEntryKind.Deduction && chargeId is { } id)
        {
            var match = (await OpenAsync(entry.LeaseId, cancellationToken)).Where(o => o.Charge.Id == id && o.Charge.Kind != ChargeType.Deposit).ToList();
            if (match.Count == 0)
            {
                throw new RuleViolationException("Die gewählte Forderung ist nicht (mehr) offen oder gehört nicht zu diesem Mietverhältnis.");
            }

            var (charge, open) = match[0];
            if (entry.Amount > open)
            {
                throw new RuleViolationException($"Auf „{charge.Name}“ sind nur {open.ToString("N2", German)} € offen; mehr lässt sich nicht verrechnen.");
            }

            Add(entry, charge, entry.Amount, "Verrechnung mit der Kaution");
        }
    }

    public async Task RemoveAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var payments = await db.Set<Payment>().Where(p => p.DepositEntryId == entryId).ToListAsync(cancellationToken);
        db.RemoveRange(payments);
    }

    private void Add(DepositEntry entry, Charge charge, decimal amount, string purpose) =>
        db.Add(new Payment(entry.LeaseId, entry.Date, amount, PaymentOrigin.Deposit) { ChargeId = charge.Id, DepositEntryId = entry.Id, Purpose = purpose });

    /// <summary>Open claims including the bookings of this unit of work that are not saved yet.</summary>
    private async Task<List<(Charge Charge, decimal Open)>> OpenAsync(Guid leaseId, CancellationToken cancellationToken)
    {
        var settings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        await db.Set<Charge>().Where(c => c.LeaseId == leaseId).LoadAsync(cancellationToken);
        await db.Set<Payment>().Where(p => p.LeaseId == leaseId).LoadAsync(cancellationToken);
        var charges = db.Set<Charge>().Local.Where(c => c.LeaseId == leaseId).ToList();
        var result = TenantAccounts.Allocate(charges, db.Set<Payment>().Local.Where(p => p.LeaseId == leaseId).ToList(), settings.Allocation);
        return charges.Where(c => c.Amount > 0 && result.Open[c.Id] > 0).OrderBy(c => c.Due).ThenBy(c => c.Id).Select(c => (c, result.Open[c.Id])).ToList();
    }
}
