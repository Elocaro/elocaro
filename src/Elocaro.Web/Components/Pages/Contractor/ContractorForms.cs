using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Elocaro.Application.Tickets;
using Elocaro.Domain.Tickets;

namespace Elocaro.Web.Components.Pages.Contractor;

/// <summary>Posted comment of the contractor page.</summary>
internal sealed class ContractorCommentForm
{
    [Required(ErrorMessage = "Bitte einen Kommentar schreiben.")]
    [StringLength(4000, ErrorMessage = "Der Kommentar darf höchstens 4000 Zeichen lang sein.")]
    public string? Text { get; set; }
}

/// <summary>
/// Posted working time and material of the contractor page. Day and minutes arrive as text: the form binding would answer an unreadable
/// value with an English message.
/// </summary>
internal sealed class ContractorWorkForm : IValidatableObject
{
    public string? WorkedOn { get; set; }

    public string? Minutes { get; set; } = "0";

    [StringLength(500, ErrorMessage = "Das Material darf höchstens 500 Zeichen lang sein.")]
    public string? Material { get; set; }

    [StringLength(1000, ErrorMessage = "Die Bemerkung darf höchstens 1000 Zeichen lang sein.")]
    public string? Note { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!TryReadDay(out _))
        {
            yield return new ValidationResult("Bitte ein Datum angeben, z. B. 01.03.2027.", [nameof(WorkedOn)]);
        }

        if (!TryReadMinutes(out var minutes))
        {
            yield return new ValidationResult("Bitte ganze Minuten angeben, z. B. 90.", [nameof(Minutes)]);
        }
        else
        {
            var results = new List<ValidationResult>();
            Validator.TryValidateProperty(minutes, new ValidationContext(new WorkInput()) { MemberName = nameof(WorkInput.Minutes) }, results);
            foreach (var result in results)
            {
                yield return new ValidationResult(result.ErrorMessage, [nameof(Minutes)]);
            }
        }
    }

    /// <summary>The input for the service; call it only after the validation.</summary>
    public WorkInput ToInput()
    {
        TryReadDay(out var day);
        TryReadMinutes(out var minutes);
        return new WorkInput { WorkedOn = day, Minutes = minutes, Material = Material, Note = Note };
    }

    /// <summary>A date field posts ISO dates; browsers without a date picker send what was typed. Empty means today.</summary>
    private bool TryReadDay(out DateOnly? day)
    {
        day = null;
        if (string.IsNullOrWhiteSpace(WorkedOn))
        {
            return true;
        }

        if (!DateOnly.TryParseExact(WorkedOn.Trim(), ["yyyy-MM-dd", "d.M.yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return false;
        }

        day = parsed;
        return true;
    }

    private bool TryReadMinutes(out int minutes)
    {
        minutes = 0;
        return string.IsNullOrWhiteSpace(Minutes) || int.TryParse(Minutes, NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes);
    }
}
