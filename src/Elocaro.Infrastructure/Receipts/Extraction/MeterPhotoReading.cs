using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elocaro.Application.Audit;
using Elocaro.Application.Metering;
using Elocaro.Application.Receipts;
using Elocaro.Domain.Metering;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Receipts.Extraction;

/// <summary>Asks the configured vision model for the reading shown on a meter photo and compares the meter number if it is visible.</summary>
internal sealed class MeterPhotoReading(IReceiptExtractor extractor, ElocaroDbContext db, IAccessLog accessLog) : IMeterPhotoReading
{
    private const double SureFrom = 0.8;

    private static readonly byte[] JpegStart = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] PngStart = [0x89, 0x50, 0x4E, 0x47];

    /// <summary>The media type of a JPG or PNG photo; <c>null</c> for anything else.</summary>
    internal static string? PhotoType(ReadOnlySpan<byte> photo) =>
        photo.StartsWith(JpegStart) ? "image/jpeg" : photo.StartsWith(PngStart) ? "image/png" : null;

    public MeterPhotoReaderInfo Info
    {
        get
        {
            var info = extractor.Info;
            var notice = info.SendsToThirdParty
                ? $"Zum Auslesen wird das Foto an einen Dritten übermittelt ({info.Name}), nur auf Ihren Klick."
                : $"Das Foto wird mit {info.Name} im eigenen Netz ausgelesen.";
            return new MeterPhotoReaderInfo(info.Ready && extractor is IVisionModel, info.SendsToThirdParty, notice);
        }
    }

    public async Task<MeterPhotoResult> ReadAsync(Guid meterId, ReadOnlyMemory<byte> photo, CancellationToken cancellationToken = default)
    {
        if (!Info.Ready || extractor is not IVisionModel model)
        {
            return MeterPhotoResult.Failed("Das Auslesen von Fotos ist nicht aktiviert (siehe Einstellungen → System → Belegauslesung).");
        }

        var type = PhotoType(photo.Span);
        if (type is null)
        {
            return MeterPhotoResult.Failed("Nur Fotos als JPG oder PNG lassen sich auslesen.");
        }

        var meter = await db.Set<Meter>().AsNoTracking().SingleOrDefaultAsync(m => m.Id == meterId, cancellationToken);
        if (meter is null)
        {
            return MeterPhotoResult.Failed("Der Zähler wurde nicht gefunden.");
        }

        // The transfer is evidence for data protection: which meter photo went to which provider.
        await accessLog.LogAsync("Meter", meterId, $"Zählerfoto zur Auslesung an {model.Info.Name} übergeben", cancellationToken);
        try
        {
            var extension = type == "image/png" ? "png" : "jpg";
            var answer = await model.AskAsync([new ExtractionDocument("zaehler." + extension, type, photo)], Task(meter), cancellationToken);
            return Interpret(answer, meter.Number);
        }
        catch (ExtractionException ex)
        {
            return MeterPhotoResult.Failed(ex.Message);
        }
    }

    private static VisionTask Task(Meter meter) => new(
        $"""
        You read the current reading from a photo of a utility meter ({meter.Type}, unit {meter.MeasurementUnit}) in a German building.
        Rules:
        - Only report digits that are visible. Never guess; use null if the display is unreadable or the photo shows no meter.
        - reading: the main counter as a plain number with a dot as decimal separator and without thousands separators or unit. Digits in red,
          in a red frame or after a comma are decimal places. Ignore leading zeros, the meter number and secondary displays.
        - meter_number: the serial number of the meter if it is clearly readable, else null.
        - confidence: between 0 and 1; below 0.8 if a digit is blurry, covered, between two positions or the decimal places are unclear.
        """,
        "Read the meter on this photo.",
        "record_meter_reading",
        "Records the reading shown on the meter photo.",
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["reading"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                ["meter_number"] = new JsonObject { ["type"] = new JsonArray("string", "null") },
                ["confidence"] = new JsonObject { ["type"] = "number" },
            },
            ["required"] = new JsonArray("reading", "confidence"),
        });

    private static MeterPhotoResult Interpret(VisionAnswer answer, string expectedNumber)
    {
        if (Object(answer) is not { } root)
        {
            return MeterPhotoResult.Failed("Die Antwort enthielt keinen Zählerstand. Bitte von Hand eintragen.");
        }

        var text = Text(root, "reading")?.Trim().Replace(',', '.');
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            return MeterPhotoResult.Failed("Auf dem Foto war kein Zählerstand sicher zu erkennen. Bitte näher und ohne Spiegelung fotografieren oder von Hand eintragen.");
        }

        var warnings = new List<string>();
        if (!root.TryGetProperty("confidence", out var confidence) || confidence.ValueKind != JsonValueKind.Number || confidence.GetDouble() < SureFrom)
        {
            warnings.Add("Der Wert ist unsicher erkannt. Bitte jede Ziffer mit dem Foto vergleichen.");
        }

        if (Text(root, "meter_number") is { } number && Digits(number) is { Length: > 0 } seen && !Digits(expectedNumber).Contains(seen, StringComparison.OrdinalIgnoreCase) && !seen.Contains(Digits(expectedNumber), StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add($"Auf dem Foto steht die Zählernummer {number}, dieser Zähler hat die Nummer {expectedNumber}. Ist es der richtige Zähler?");
        }

        return new MeterPhotoResult(value, warnings, null);
    }

    private static JsonElement? Object(VisionAnswer answer)
    {
        if (answer.Structured is { ValueKind: JsonValueKind.Object } structured)
        {
            return structured;
        }

        var text = answer.Text ?? "";
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonElement.Parse(text[start..(end + 1)]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) => !root.TryGetProperty(name, out var value) ? null : value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    private static string Digits(string number) => new([.. number.Where(char.IsLetterOrDigit)]);
}
