using System.Globalization;
using System.Text.RegularExpressions;
using Elocaro.Application.Metering;
using Elocaro.Application.Receipts;
using Elocaro.Domain.Metering;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Receipts.Extraction;

/// <summary>
/// Reads the reading from a meter photo with the text recognition of the own server: quick, no model server and no transfer to third parties.
/// The result is only a suggestion; what cannot be read safely is left empty or comes with a warning.
/// </summary>
internal sealed partial class LocalOcrMeterPhotoReading(ILocalOcr ocr, ElocaroDbContext db) : IMeterPhotoReading
{
    private const double SureFrom = 0.85;
    private const int MinDigits = 2;
    private const int MaxDigits = 10;

    public MeterPhotoReaderInfo Info { get; } = new(
        Ready: true,
        SendsToThirdParty: false,
        "Das Foto wird auf dem eigenen Server mit einer Texterkennung ausgelesen und nicht übermittelt. Das Ergebnis ist nur ein Vorschlag.");

    public async Task<MeterPhotoResult> ReadAsync(Guid meterId, ReadOnlyMemory<byte> photo, CancellationToken cancellationToken = default)
    {
        if (MeterPhotoReading.PhotoType(photo.Span) is null)
        {
            return MeterPhotoResult.Failed("Nur Fotos als JPG oder PNG lassen sich auslesen.");
        }

        var meter = await db.Set<Meter>().AsNoTracking().SingleOrDefaultAsync(m => m.Id == meterId, cancellationToken);
        if (meter is null)
        {
            return MeterPhotoResult.Failed("Der Zähler wurde nicht gefunden.");
        }

        try
        {
            return Pick(await ocr.ReadAsync(photo, cancellationToken), meter.Number, meter.MeasurementUnit);
        }
        catch (ExtractionException ex)
        {
            return MeterPhotoResult.Failed(ex.Message);
        }
    }

    /// <summary>Chooses the reading among the lines: the tallest, safest number that is not the meter number.</summary>
    internal static MeterPhotoResult Pick(IReadOnlyList<OcrLine> lines, string meterNumber, MeasurementUnit unit)
    {
        var numberDigits = Digits(meterNumber);
        var candidates = lines
            .SelectMany(line => Numbers(line.Text).Select(text => (Line: line, Text: text, Digits: Digits(text))))
            .Where(c => c.Digits.Length is >= MinDigits and <= MaxDigits)
            .Where(c => numberDigits.Length < 4 || !(c.Digits.Contains(numberDigits, StringComparison.Ordinal) || numberDigits.Contains(c.Digits, StringComparison.Ordinal)))
            .OrderByDescending(c => c.Line.Height * c.Line.Score * (c.Digits.Length >= 4 ? 1.5 : 1))
            .ToList();

        if (candidates.Count == 0 || !decimal.TryParse(Normalize(candidates[0].Text), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            return MeterPhotoResult.Failed("Auf dem Foto war kein Zählerstand zu erkennen. Bitte näher und ohne Spiegelung fotografieren oder von Hand eintragen.");
        }

        var best = candidates[0];
        var warnings = new List<string>();
        if (best.Line.Score < SureFrom)
        {
            warnings.Add("Der Wert ist unsicher erkannt. Bitte jede Ziffer mit dem Foto vergleichen.");
        }

        if (candidates.Skip(1).Any(c => c.Digits.Length >= 4 && c.Digits != best.Digits))
        {
            warnings.Add("Auf dem Foto stehen mehrere Zahlen. Bitte prüfen, ob die richtige übernommen wurde.");
        }

        if (unit is MeasurementUnit.CubicMeters && !best.Text.Contains('.', StringComparison.Ordinal) && !best.Text.Contains(',', StringComparison.Ordinal))
        {
            warnings.Add("Rote Nachkommastellen werden nicht erkannt. Bitte prüfen, ob sie zum Stand gehören.");
        }

        return new MeterPhotoResult(value, warnings, null);
    }

    /// <summary>The digit groups of a line; spaces between digits belong together ("0 0 1 2 3").</summary>
    private static IEnumerable<string> Numbers(string text) =>
        NumberPattern().Matches(SpaceBetweenDigits().Replace(text, "")).Select(m => m.Value);

    private static string Digits(string text) => new([.. text.Where(char.IsDigit)]);

    /// <summary>"1.234,5" and "1234,5" become "1234.5"; one separator alone is the decimal separator.</summary>
    private static string Normalize(string text)
    {
        var last = text.LastIndexOfAny(['.', ',']);
        if (last < 0)
        {
            return text;
        }

        return Digits(text[..last]) + "." + Digits(text[(last + 1)..]);
    }

    [GeneratedRegex(@"(?<=\d)\s+(?=\d)", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SpaceBetweenDigits();

    [GeneratedRegex(@"\d(?:[\d.,]*\d)?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NumberPattern();
}
