using Elocaro.Domain.Leases;

namespace Elocaro.Application.Leases;

/// <summary>A claim of the tenant account as the deposit account sees it.</summary>
/// <param name="Open">Open amount of the claim; for the claim an entry already settles, the settled amount.</param>
public sealed record DepositClaim(Guid ChargeId, string Name, DateOnly Due, decimal Open);

/// <summary>
/// Connects the deposit account with the tenant account (implemented by the finance module): a received deposit settles the deposit claims,
/// a set-off settles the chosen claim. Nothing is saved; the caller saves together with the deposit entry.
/// </summary>
public interface IDepositAccounting
{
    /// <summary>Open claims of a lease without the deposit claims, oldest first.</summary>
    Task<IReadOnlyList<DepositClaim>> OpenClaimsAsync(Guid leaseId, CancellationToken cancellationToken = default);

    /// <summary>Per deposit entry the claim it settles (set-offs).</summary>
    Task<IReadOnlyDictionary<Guid, DepositClaim>> SettledAsync(IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the payments of the entry. Received: settles the open deposit claims, <paramref name="chargeId"/> first. Set-off: settles
    /// <paramref name="chargeId"/> (nothing without it). Other kinds book nothing.
    /// </summary>
    Task BookAsync(DepositEntry entry, Guid? chargeId, CancellationToken cancellationToken = default);

    /// <summary>Removes the payments of the entry.</summary>
    Task RemoveAsync(Guid entryId, CancellationToken cancellationToken = default);
}
