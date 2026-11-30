using Elocaro.Application.Receipts;
using Elocaro.Domain.Bank;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Bank;

/// <summary>Tells the receipts which bank transactions are assigned to them.</summary>
internal sealed class ReceiptTransactions(ElocaroDbContext db) : IReceiptTransactions
{
    public async Task<IReadOnlyList<ReceiptTransactionLink>> ForReceiptAsync(Guid receiptId, CancellationToken cancellationToken = default)
    {
        var rows = await (from a in db.Set<TransactionAssignment>().AsNoTracking()
                          join t in db.Set<Transaction>().AsNoTracking() on a.TransactionId equals t.Id
                          where a.ReceiptId == receiptId
                          orderby t.BookingDate, a.Id
                          select new { t.Id, t.BookingDate, a.Amount, a.CostItemId }).ToListAsync(cancellationToken);
        return rows.Select(r => new ReceiptTransactionLink(r.Id, r.BookingDate, Math.Abs(r.Amount), r.CostItemId)).ToList();
    }
}
