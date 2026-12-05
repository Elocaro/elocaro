using Elocaro.Application.Leases;
using Elocaro.Domain.Leases;

namespace Elocaro.Infrastructure.Leases;

/// <summary>
/// Deposit entries as part of a larger booking (bank assignment, payment on a deposit claim): the same rules and the same connection to the
/// tenant account as in the deposit account, but nothing is saved.
/// </summary>
internal interface IDepositBooking
{
    Task<DepositEntry> BookAsync(Guid leaseId, DepositEntryInput input, Guid? transactionId, CancellationToken cancellationToken = default);

    /// <summary>Removes an entry with its payments; refused if refunds and set-offs would then exceed the received deposit.</summary>
    Task RemoveAsync(Guid entryId, CancellationToken cancellationToken = default);
}
