using Elocaro.Domain.Common;

namespace Elocaro.Domain.Payments;

public enum PaymentFileKind
{
    /// <summary>SEPA direct debit file (pain.008).</summary>
    DirectDebit = 0,

    /// <summary>SEPA credit transfer file (pain.001).</summary>
    CreditTransfer = 1,
}

/// <summary>
/// A SEPA file Elocaro built, and what is in it. Elocaro does not know whether the landlord uploaded it, so the items count as submitted until the
/// file is discarded (the landlord says it was not submitted) or the bank import has settled them. This keeps one item from going into two files.
/// </summary>
public sealed class PaymentFile : Entity
{
    private readonly List<PaymentFileItem> items = [];

    private PaymentFile()
    {
        FileName = "";
    }

    public PaymentFile(PaymentFileKind kind, DateOnly executionDate, string fileName, IEnumerable<PaymentFileItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        Kind = kind;
        ExecutionDate = executionDate;
        FileName = fileName;
        this.items.AddRange(items);
    }

    public PaymentFileKind Kind { get; private set; }

    /// <summary>Collection date (direct debit) or execution date (transfer).</summary>
    public DateOnly ExecutionDate { get; private set; }

    public string FileName { get; private set; }

    /// <summary>Set when the landlord marked the file as not submitted; its items are free again.</summary>
    public DateTimeOffset? DiscardedAt { get; private set; }

    public IReadOnlyList<PaymentFileItem> Items => items;

    public bool IsActive => DiscardedAt is null;

    public void Discard(DateTimeOffset now)
    {
        if (DiscardedAt is not null)
        {
            throw new RuleViolationException("Die Datei wurde bereits verworfen.");
        }

        DiscardedAt = now;
    }
}

/// <summary>One collection or transfer in a <see cref="PaymentFile"/>.</summary>
public sealed class PaymentFileItem : Entity
{
    private PaymentFileItem()
    {
        Key = "";
    }

    /// <param name="key">Selection key of the candidate (<c>debit:{lease}:{due}</c>, <c>receipt:{id}</c>, <c>credit:{lease}</c>, <c>deposit:{lease}</c>).</param>
    /// <param name="amount">Amount in the file; a later, different amount under the same key is a new case.</param>
    /// <param name="mandateId">Mandate used by a collection.</param>
    public PaymentFileItem(string key, decimal amount, Guid? mandateId = null)
    {
        Key = key;
        Amount = amount;
        MandateId = mandateId;
    }

    public Guid PaymentFileId { get; private set; }

    public string Key { get; private set; }

    public decimal Amount { get; private set; }

    public Guid? MandateId { get; private set; }
}
