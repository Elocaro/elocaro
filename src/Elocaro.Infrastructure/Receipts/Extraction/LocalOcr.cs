using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Elocaro.Application.Receipts;
using Microsoft.Extensions.Options;

namespace Elocaro.Infrastructure.Receipts.Extraction;

/// <summary>One line of text found on a photo.</summary>
/// <param name="Score">Mean recognition probability of the characters, 0 to 1.</param>
/// <param name="Height">Height of the line's box in pixels; the main display of a meter has the tallest digits.</param>
internal sealed record OcrLine(string Text, double Score, double Height);

/// <summary>Text recognition on the own server.</summary>
internal interface ILocalOcr
{
    Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> image, CancellationToken cancellationToken = default);
}

/// <summary>The answer of the <c>ocr</c> service (<c>src/Elocaro.Ocr</c>).</summary>
internal sealed record OcrAnswer(IReadOnlyList<OcrLine>? Lines);

/// <summary>
/// Sends the photo to the <c>ocr</c> container (compose profile <c>ocr</c>, PP-OCRv5 through RapidOCR) on the internal network.
/// The photo leaves the application, but not the server.
/// </summary>
internal sealed class HttpLocalOcr(HttpClient http, IOptions<MeterPhotoReadingOptions> options) : ILocalOcr
{
    internal const string Unavailable = "Die Texterkennung ist nicht erreichbar. Läuft der Container „ocr“ (COMPOSE_PROFILES=ocr)?";

    public async Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> image, CancellationToken cancellationToken = default)
    {
        var ocr = options.Value.Ocr;
        using var content = new ReadOnlyMemoryContent(image);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(ocr.TimeoutSeconds));
        try
        {
            using var response = await http.PostAsync(new Uri(ocr.BaseUrl, "read"), content, timeout.Token);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new ExtractionException("Das Foto lässt sich nicht öffnen.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new ExtractionException(Unavailable);
            }

            var answer = await response.Content.ReadFromJsonAsync<OcrAnswer>(timeout.Token);
            return answer?.Lines ?? throw new ExtractionException("Die Texterkennung hat unerwartet geantwortet.");
        }
        catch (HttpRequestException ex)
        {
            throw new ExtractionException(Unavailable, ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ExtractionException("Die Texterkennung hat nicht rechtzeitig geantwortet.", ex);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new ExtractionException("Die Texterkennung hat unerwartet geantwortet.", ex);
        }
    }
}
