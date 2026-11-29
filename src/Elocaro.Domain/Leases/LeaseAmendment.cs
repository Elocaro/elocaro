using Elocaro.Domain.Common;

namespace Elocaro.Domain.Leases;

/// <summary>
/// A recorded change of the lease terms agreed after signing (Nachtrag / Änderungsvereinbarung): what was changed and from when.
/// It documents the agreement; the figures themselves (rent, parties, term) are changed in the lease as usual.
/// </summary>
public sealed class LeaseAmendment : Entity
{
    public const int MaxSubjectLength = 200;
    public const int MaxDescriptionLength = 2000;

    private LeaseAmendment()
    {
        Subject = "";
    }

    public LeaseAmendment(Guid leaseId, DateOnly effectiveOn, string subject, string? description = null)
    {
        LeaseId = leaseId;
        Subject = "";
        Correct(effectiveOn, subject, description);
    }

    public Guid LeaseId { get; private set; }

    /// <summary>From when the change applies.</summary>
    public DateOnly EffectiveOn { get; private set; }

    public string Subject { get; private set; }

    public string? Description { get; private set; }

    /// <summary>Sets the details with the same rules as when creating the amendment.</summary>
    public void Correct(DateOnly effectiveOn, string subject, string? description)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new RuleViolationException("Bitte angeben, was geändert wurde.");
        }

        if (subject.Trim().Length > MaxSubjectLength)
        {
            throw new RuleViolationException($"Der Betreff darf höchstens {MaxSubjectLength} Zeichen lang sein.");
        }

        if (description is not null && description.Trim().Length > MaxDescriptionLength)
        {
            throw new RuleViolationException($"Die Beschreibung darf höchstens {MaxDescriptionLength} Zeichen lang sein.");
        }

        EffectiveOn = effectiveOn;
        Subject = subject.Trim();
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
    }
}
