using Elocaro.Application.Common;
using Elocaro.Application.Payments;
using Elocaro.Domain.Common;
using Elocaro.Domain.Payments;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Payments;

/// <summary>Remembers which items are in the SEPA files built so far, so that nothing is submitted twice, and lets the landlord discard a file that was not submitted.</summary>
internal sealed class PaymentFiles(ElocaroDbContext db, TimeProvider clock) : IPaymentFiles
{
    public Task<Result> DiscardAsync(Guid fileId, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var file = await db.Set<PaymentFile>().Include(f => f.Items).SingleOrDefaultAsync(f => f.Id == fileId, cancellationToken) ?? throw new NotFoundException();
            file.Discard(clock.GetUtcNow());

            // A one-off mandate was used up by this file; taken back, it can be used once more.
            var mandateIds = file.Items.Select(i => i.MandateId).OfType<Guid>().Distinct().ToList();
            foreach (var mandate in await db.Set<DirectDebitMandate>().Where(m => mandateIds.Contains(m.Id) && m.Sequence == MandateSequence.OneOff).ToListAsync(cancellationToken))
            {
                if (mandate.LastCollectedOn == file.ExecutionDate)
                {
                    mandate.SetLastCollection(null);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return fileId;
        });

    /// <summary>The items of files that were not discarded, by key, newest file first.</summary>
    internal static async Task<ILookup<string, (PaymentFileRef File, decimal Amount)>> ActiveAsync(ElocaroDbContext db, PaymentFileKind kind, CancellationToken cancellationToken)
    {
        var files = await db.Set<PaymentFile>().AsNoTracking().Include(f => f.Items).Where(f => f.Kind == kind && f.DiscardedAt == null).ToListAsync(cancellationToken);
        return files.OrderByDescending(f => f.CreatedAt)
            .SelectMany(f => f.Items.Select(i => (i.Key, File: new PaymentFileRef(f.Id, f.CreatedAt, f.ExecutionDate), i.Amount)))
            .ToLookup(x => x.Key, x => (x.File, x.Amount), StringComparer.Ordinal);
    }

    /// <summary>The file holding this key with this amount; a different amount under the same key is a new case (e.g. a new credit).</summary>
    internal static PaymentFileRef? Find(ILookup<string, (PaymentFileRef File, decimal Amount)> inFiles, string key, decimal amount) =>
        inFiles[key].Where(x => x.Amount == amount).Select(x => x.File).FirstOrDefault();

    /// <summary>
    /// The file holding this key, whatever the amount: a rent that was submitted stays blocked even if a part payment lowers the open
    /// amount before the collection is booked, otherwise the remainder would be collected on top.
    /// </summary>
    internal static PaymentFileRef? FindAnyAmount(ILookup<string, (PaymentFileRef File, decimal Amount)> inFiles, string key) =>
        inFiles[key].Select(x => x.File).FirstOrDefault();
}
