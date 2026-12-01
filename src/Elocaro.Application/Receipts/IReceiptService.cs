using System.ComponentModel.DataAnnotations;
using Elocaro.Application.Common;
using Elocaro.Domain.Receipts;

namespace Elocaro.Application.Receipts;

/// <summary>Incoming invoices with files and split into cost items.</summary>
public interface IReceiptService
{
    Task<IReadOnlyList<ReceiptRow>> SearchAsync(ReceiptQuery query, CancellationToken cancellationToken = default);

    Task<ReceiptDetails?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Descriptions of receipts with the same supplier and invoice number (a probable double entry, e.g. mail inbox and manual
    /// entry). Only a warning, never a block: some suppliers reuse numbers. Empty without invoice number.
    /// </summary>
    Task<IReadOnlyList<DuplicateReceipt>> FindDuplicatesAsync(ReceiptInput data, CancellationToken cancellationToken = default);

    /// <summary>Creates the receipt for already stored files, optionally right away with one item for the whole amount.</summary>
    Task<Result> CreateAsync(ReceiptInput data, IReadOnlyList<Guid> fileIds, CostItemInput? position = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the receipt with several items in one step. The amounts are taken as entered; an item without amount takes the rest
    /// and therefore has to be the last one.
    /// </summary>
    Task<Result> CreateWithItemsAsync(ReceiptInput data, IReadOnlyList<Guid> fileIds, IReadOnlyList<CostItemInput> positions, CancellationToken cancellationToken = default);

    Task<Result> UpdateAsync(Guid id, ReceiptInput data, CancellationToken cancellationToken = default);

    Task<Result> AddFilesAsync(Guid id, IReadOnlyList<Guid> fileIds, CancellationToken cancellationToken = default);

    Task<Result> RemoveFileAsync(Guid id, Guid fileId, CancellationToken cancellationToken = default);

    Task<Result> AddItemAsync(Guid id, CostItemInput input, CancellationToken cancellationToken = default);

    Task<Result> RemoveCostItemAsync(Guid id, Guid positionId, CancellationToken cancellationToken = default);

    /// <summary>Corrects an item in place (cost type, amount, property, unit, period ...).</summary>
    Task<Result> UpdateCostItemAsync(Guid id, Guid positionId, CostItemInput input, CancellationToken cancellationToken = default);

    Task<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task<ReceiptOptions> OptionsAsync(CancellationToken cancellationToken = default);
}

/// <param name="Year">Invoice date or service period within the year.</param>
/// <param name="Unpaid">Neither payment date nor assigned transaction.</param>
public sealed record ReceiptQuery(
    int? Year = null,
    Guid? PropertyId = null,
    string? CostType = null,
    bool Unpaid = false,
    bool Unallocated = false,
    string? Text = null);

public sealed class ReceiptInput
{
    /// <summary>The receipt arrives without amount (mail inbox): zero is allowed until the amount is entered.</summary>
    public bool Incomplete { get; set; }

    public Guid? SupplierId { get; set; }

    [StringLength(200)]
    public string? SupplierName { get; set; }

    [StringLength(100)]
    public string? InvoiceNumber { get; set; }

    [Required(ErrorMessage = "Bitte das Rechnungsdatum angeben.")]
    public DateOnly? InvoiceDate { get; set; }

    public DateOnly? ServiceFrom { get; set; }

    public DateOnly? ServiceTo { get; set; }

    [Required(ErrorMessage = "Bitte den Rechnungsbetrag (brutto) angeben.")]
    [Range(typeof(decimal), "-1000000", "1000000", ParseLimitsInInvariantCulture = true)]
    public decimal? Gross { get; set; }

    [Range(typeof(decimal), "-1000000", "1000000", ParseLimitsInInvariantCulture = true)]
    public decimal? Net { get; set; }

    [Range(typeof(decimal), "-1000000", "1000000", ParseLimitsInInvariantCulture = true)]
    public decimal? Vat { get; set; }

    public DateOnly? DueOn { get; set; }

    public DateOnly? PaidOn { get; set; }

    [Range(typeof(decimal), "0", "100000000", ParseLimitsInInvariantCulture = true)]
    public decimal? FuelQuantity { get; set; }

    [StringLength(10)]
    public string? FuelUnit { get; set; }

    [Range(typeof(decimal), "0", "100000000", ParseLimitsInInvariantCulture = true)]
    public decimal? Co2Kg { get; set; }

    /// <summary>Annual statement of a supplier: replaces the cost calculated from a supply contract.</summary>
    public bool SupplierStatement { get; set; }

    [StringLength(2000)]
    public string? Note { get; set; }
}

public sealed class CostItemInput
{
    [Required(ErrorMessage = "Bitte die Kostenart wählen.")]
    public string CostType { get; set; } = "";

    /// <summary>Empty = remaining part not yet split.</summary>
    [Range(typeof(decimal), "-1000000", "1000000", ParseLimitsInInvariantCulture = true)]
    public decimal? Amount { get; set; }

    [Required(ErrorMessage = "Bitte das Objekt wählen.")]
    public Guid? PropertyId { get; set; }

    public Guid? UnitId { get; set; }

    /// <summary>Own subtype of the cost type (optional, must belong to the cost type).</summary>
    public Guid? SubtypeId { get; set; }

    /// <summary>Empty = service period or calendar year of the invoice date.</summary>
    public DateOnly? From { get; set; }

    public DateOnly? To { get; set; }

    /// <summary>Empty = according to the cost type.</summary>
    public bool? Allocable { get; set; }

    public Section35a Section35a { get; set; }

    /// <summary>Only for heating costs (cost types 4 to 6): fuel, operating power, maintenance ...; empty = automatic.</summary>
    public HeatingCostKind? HeatingKind { get; set; }

    [Range(typeof(decimal), "0", "1000000", ParseLimitsInInvariantCulture = true)]
    public decimal? LaborCosts { get; set; }

    [StringLength(500)]
    public string? Note { get; set; }
}

public sealed record ReceiptRow(
    Guid Id,
    string Supplier,
    string? InvoiceNumber,
    DateOnly InvoiceDate,
    decimal Gross,
    decimal Allocated,
    IReadOnlyList<string> CostTypes,
    IReadOnlyList<string> Properties,
    DateOnly? PaidOn,
    int Files,
    bool Incomplete = false);

public sealed record ReceiptDetails(
    Guid Id,
    ReceiptInput Data,
    string Supplier,
    IReadOnlyList<ReceiptFileView> Files,
    IReadOnlyList<CostItemView> Items,
    decimal Allocated,
    decimal Open,
    IReadOnlyList<ReceiptTransactionLink> Transactions);

public sealed record ReceiptFileView(Guid FileId, string Name, string MimeType, int Page);

public sealed record CostItemView(
    Guid Id,
    string CostType,
    string CostTypeText,
    decimal Amount,
    string Property,
    string? Unit,
    string? Subtype,
    Domain.Common.Period BillingPeriod,
    bool Allocable,
    Section35a Section35a,
    decimal? LaborCosts,
    string? Note,
    HeatingCostKind? HeatingKind = null,
    Guid PropertyId = default,
    Guid? UnitId = null,
    Guid? SubtypeId = null);

public sealed record ReceiptOptions(IReadOnlyList<ReferenceOption> Suppliers, IReadOnlyList<ReferenceOption> Properties, IReadOnlyList<ReferenceOption> Units, IReadOnlyList<SubtypeOption> Subtypes);

public sealed record SubtypeOption(Guid Id, string CostType, string Name);

public sealed record ReferenceOption(Guid Id, string Name);

/// <summary>An existing receipt with the same supplier and invoice number as a receipt about to be created.</summary>
public sealed record DuplicateReceipt(Guid Id, string Text);
