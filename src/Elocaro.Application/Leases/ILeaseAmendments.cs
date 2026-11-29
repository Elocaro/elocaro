using System.ComponentModel.DataAnnotations;
using Elocaro.Application.Common;

namespace Elocaro.Application.Leases;

/// <summary>Amendments (Nachträge) of a lease: the record of what was agreed to change after signing.</summary>
public interface ILeaseAmendments
{
    /// <summary>Newest effective date first.</summary>
    Task<IReadOnlyList<LeaseAmendmentRow>> ListAsync(Guid leaseId, CancellationToken cancellationToken = default);

    Task<Result> AddAsync(Guid leaseId, LeaseAmendmentInput input, CancellationToken cancellationToken = default);

    Task<Result> UpdateAsync(Guid amendmentId, LeaseAmendmentInput input, CancellationToken cancellationToken = default);

    Task<Result> DeleteAsync(Guid amendmentId, CancellationToken cancellationToken = default);
}

public sealed class LeaseAmendmentInput
{
    [Required(ErrorMessage = "Bitte angeben, ab wann die Änderung gilt.")]
    public DateOnly? EffectiveOn { get; set; }

    [Required(ErrorMessage = "Bitte angeben, was geändert wurde.")]
    [StringLength(200)]
    public string? Subject { get; set; }

    [StringLength(2000)]
    public string? Description { get; set; }
}

public sealed record LeaseAmendmentRow(Guid Id, DateOnly EffectiveOn, string Subject, string? Description);
