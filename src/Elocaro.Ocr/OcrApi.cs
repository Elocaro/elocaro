namespace Elocaro.Ocr;

/// <summary>The lines found on a photo, as the Elocaro app reads them.</summary>
public sealed record OcrResponse(IReadOnlyList<OcrLine> Lines);

/// <summary>
/// Internal API for the Elocaro app (compose network only, no port is published): the body of <c>POST /read</c> is the photo (JPG or PNG).
/// Nothing is stored; the photo exists only while the request runs.
/// </summary>
internal static class OcrApi
{
    /// <summary>Upper limit for a photo; phone photos are 2 to 8 MB.</summary>
    public const long MaxPhotoBytes = 20L * 1024 * 1024;

    public static void MapOcrApi(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok("ok"));

        app.MapPost("/read", async (HttpRequest request, OcrEngine engine, CancellationToken cancellationToken) =>
        {
            using var photo = new MemoryStream();
            await request.Body.CopyToAsync(photo, cancellationToken);
            if (photo.Length == 0)
            {
                return Results.Problem("Das Foto fehlt.", statusCode: StatusCodes.Status400BadRequest);
            }

            try
            {
                return Results.Ok(new OcrResponse(await engine.ReadAsync(photo.ToArray(), cancellationToken)));
            }
            catch (UnreadableImageException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });
    }
}
