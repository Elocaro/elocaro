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

            // The account as it was before this return: later bookings, this return and its fee did not exist yet.
            var before = payments.Where(p => p.Id == original.Id || (p.IsReversal ? p.Date < back.Date : p.Date <= back.Date)).ToList();
            var claims = charges.Where(c => c.Kind != ChargeType.ReturnedDebitFee || c.Due < back.Date).ToList();
            var shares = TenantAccounts.Allocate(claims, before, order).Shares.Where(s => s.CreditId == original.Id).ToList();
            yield return new LaterReturn(original, back, shares);
        }
    }
}
