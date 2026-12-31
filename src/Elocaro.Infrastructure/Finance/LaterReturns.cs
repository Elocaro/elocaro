using Elocaro.Domain.Common;
using Elocaro.Domain.Finance;

namespace Elocaro.Infrastructure.Finance;

/// <summary>A returned direct debit booked in a later year than the payment it takes back, with the claims that payment had settled.</summary>
internal sealed record LaterReturn(Payment Original, Payment Return, IReadOnlyList<AllocationShare> Shares);

/// <summary>
/// Cash-basis principle (§ 11 EStG): within one year a payment and its return cancel each other and the allocation leaves both out. Across the turn
/// of the year the payment stays income of its year and the return is negative income of the year the bank took the money back.
/// </summary>
internal static class LaterReturns
{
    public static IEnumerable<LaterReturn> Of(IReadOnlyCollection<Charge> charges, IReadOnlyCollection<Payment> payments, AllocationOrder order)
    {
        var byId = payments.ToDictionary(p => p.Id);
        foreach (var back in payments.Where(p => p.IsReversal).OrderBy(p => p.Date).ThenBy(p => p.Id))
        {
            if (!byId.TryGetValue(back.ReversesPaymentId!.Value, out var original) || original.Date.Year == back.Date.Year)
            {
                continue;
            }

            var shares = Before(back, charges, payments, order).Shares.Where(s => s.CreditId == original.Id).ToList();
            yield return new LaterReturn(original, back, shares);
        }
    }

    /// <summary>The claims that were settled before a returned direct debit and are open (again) or open to a larger part because of it.</summary>
    public static Dictionary<Guid, Reopening> Reopened(IReadOnlyCollection<Charge> charges, IReadOnlyCollection<Payment> payments, AllocationResult now, AllocationOrder order)
    {
        var result = new Dictionary<Guid, Reopening>();
        var bookedOn = payments.Select(p => (p.Id, p.CreatedAt)).Concat(charges.Select(c => (c.Id, c.CreatedAt))).ToDictionary(b => b.Id, b => GermanTime.Today(b.CreatedAt));
        foreach (var back in payments.Where(p => p.IsReversal).OrderBy(p => p.CreatedAt).ThenBy(p => p.Id))
        {
            var before = Before(back, charges, payments, order);
            foreach (var settled in before.Shares.GroupBy(s => s.ClaimId).Where(g => now.Open.GetValueOrDefault(g.Key) > before.Open[g.Key]))
            {
                result[settled.Key] = new Reopening(settled.Max(s => bookedOn[s.CreditId]), bookedOn[back.Id]);
            }
        }

        return result;
    }

    /// <summary>The account as it was before this return: later bookings, this return and its fee did not exist yet.</summary>
    private static AllocationResult Before(Payment back, IReadOnlyCollection<Charge> charges, IReadOnlyCollection<Payment> payments, AllocationOrder order)
    {
        var before = payments.Where(p => p.Id == back.ReversesPaymentId || (p.IsReversal ? p.Date < back.Date : p.Date <= back.Date)).ToList();
        var claims = charges.Where(c => c.Kind != ChargeType.ReturnedDebitFee || c.Due < back.Date).ToList();
        return TenantAccounts.Allocate(claims, before, order);
    }
}
