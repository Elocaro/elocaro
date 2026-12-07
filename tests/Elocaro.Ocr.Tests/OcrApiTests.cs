using System.Net;
using System.Net.Http.Json;
using Elocaro.Ocr;
using Microsoft.AspNetCore.Mvc.Testing;
using SkiaSharp;

namespace Elocaro.Ocr.Tests;

/// <summary>The OCR service with the real models: clear digits on an image are read, bad input is rejected.</summary>
public sealed class OcrApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient client;

    public OcrApiTests(WebApplicationFactory<Program> factory) => client = factory.CreateClient();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Health_answers()
    {
        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("48213", 160)]
    [InlineData("1234,5", 100)]
    public async Task Clear_digits_are_read(string digits, int size)
    {
        using var content = new ByteArrayContent(Display(digits, size));

        using var response = await client.PostAsync(new Uri("/read", UriKind.Relative), content, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = await response.Content.ReadFromJsonAsync<OcrResponse>(Ct);
        var line = Assert.Single(answer!.Lines);
        Assert.Equal(digits, line.Text);
        Assert.InRange(line.Score, 0.8, 1.0);
        Assert.True(line.Height > 20);
    }

    [Fact]
    public async Task A_rotated_photo_is_turned_upright_by_its_orientation()
    {
        using var content = new ByteArrayContent(RotatedPhoto("48213", 160));

        using var response = await client.PostAsync(new Uri("/read", UriKind.Relative), content, Ct);

        var answer = await response.Content.ReadFromJsonAsync<OcrResponse>(Ct);
        Assert.Contains(answer!.Lines, l => l.Text == "48213");
    }

    [Fact]
    public async Task Something_that_is_no_image_or_nothing_at_all_is_rejected()
    {
        using var text = new ByteArrayContent("kein Bild"u8.ToArray());
        using var empty = new ByteArrayContent([]);

        using var notAnImage = await client.PostAsync(new Uri("/read", UriKind.Relative), text, Ct);
        using var nothing = await client.PostAsync(new Uri("/read", UriKind.Relative), empty, Ct);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, notAnImage.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, nothing.StatusCode);
    }

    private static SKBitmap Upright(string digits, int size)
    {
        var bitmap = new SKBitmap(900, 400);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var font = new SKFont(SKTypeface.Default, size);
        using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        canvas.DrawText(digits, 120, 250, SKTextAlign.Left, font, paint);
        return bitmap;
    }

    private static byte[] Display(string digits, int size)
    {
        using var bitmap = Upright(digits, size);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// A portrait photo as phones store it: the pixels lie turned by 90 degrees and the EXIF orientation 6 ("rotate by 90 degrees clockwise to
    /// show") says how to turn them back.
    /// </summary>
    private static byte[] RotatedPhoto(string digits, int size)
    {
        using var upright = Upright(digits, size);
        using var stored = new SKBitmap(upright.Height, upright.Width);
        using (var canvas = new SKCanvas(stored))
        {
            // Counterclockwise, so that turning it clockwise shows it upright.
            canvas.Translate(0, upright.Width);
            canvas.RotateDegrees(-90);
            using var picture = SKImage.FromBitmap(upright);
            canvas.DrawImage(picture, 0, 0, SKSamplingOptions.Default);
        }

        using var image = SKImage.FromBitmap(stored);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, // TIFF header, little endian, first directory at 8
            0x01, 0x00, // one entry
            0x12, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, // orientation, SHORT, 1 value: 6
            0x00, 0x00, 0x00, 0x00, // no further directory
        ];
        var bytes = jpeg.ToArray();
        return [.. bytes[..2], .. exif, .. bytes[2..]];
    }
}
