namespace Elocaro.Application.Receipts;

/// <summary>
/// Which bank transactions are assigned to a receipt. Defined here and implemented by the bank module, so that receipts do not
/// depend on it: a receipt or item with an assigned transaction must not be deleted or reduced below the assigned amount.
/// </summary>
public interface IReceiptTransactions
{
    /// <summary>The assignments of transactions to the receipt and its items, oldest booking first.</summary>
    Task<IReadOnlyList<ReceiptTransactionLink>> ForReceiptAsync(Guid receiptId, CancellationToken cancellationToken = default);
}

/// <summary>A bank transaction assigned to a receipt (or to one of its items).</summary>
/// <param name="TransactionId">The transaction; the assignment page is <c>/verwaltung/bank/umsaetze/{id}/zuordnen</c>.</param>
/// <param name="BookingDate">Booking date of the transaction.</param>
/// <param name="Amount">Amount of this part (positive, regardless of the direction of the transaction).</param>
/// <param name="CostItemId">The item the part belongs to.</param>
public sealed record ReceiptTransactionLink(Guid TransactionId, DateOnly BookingDate, decimal Amount, Guid? CostItemId);
