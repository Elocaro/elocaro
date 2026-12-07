using RapidOcrNet;
using SkiaSharp;

namespace Elocaro.Ocr;

/// <summary>One line of text found on a photo.</summary>
/// <param name="Score">Mean recognition probability of the characters, 0 to 1.</param>
/// <param name="Height">Height of the line's box in pixels; the main display of a meter has the tallest digits.</param>
public sealed record OcrLine(string Text, double Score, double Height);

/// <summary>The photo cannot be opened as an image.</summary>
internal sealed class UnreadableImageException : Exception
{
    public UnreadableImageException()
        : base("Das Foto lässt sich nicht öffnen.")
    {
    }
}

/// <summary>
/// PP-OCRv5 (detector, direction classifier, latin recognizer) through RapidOcrNet and ONNX Runtime. The models (about 13 MB) come with the
/// NuGet package and are copied next to the application. They are loaded with the first photo, not at startup.
/// </summary>
internal sealed class OcrEngine : IDisposable
{
    // Longer side the detector works at: large enough for the digits of a display filling a third of a phone photo.
    private const int LongSide = 1280;

    private readonly SemaphoreSlim gate = new(1, 1);
    private RapidOcr? ocr;

    public async Task<IReadOnlyList<OcrLine>> ReadAsync(ReadOnlyMemory<byte> image, CancellationToken cancellationToken = default)
    {
        using var bitmap = Decode(image.Span) ?? throw new UnreadableImageException();

        // One photo at a time: the session is built once and a second parallel run would only slow both down.
        await gate.WaitAsync(cancellationToken);
        try
        {
            ocr ??= Load();
            var result = await ocr.DetectAsync(bitmap, RapidOcrOptions.Default with { ImgResize = LongSide }, progress: null, cancellationToken);
            return [.. result.TextBlocks.Select(block => new OcrLine(
                block.Text ?? "",
                block.CharScores is { Length: > 0 } scores ? scores.Average() : 0,
                Height(block.BoxPoints)))];
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        ocr?.Dispose();
        gate.Dispose();
    }

    // Explicit paths: the package would look relative to the working directory.
    private static RapidOcr Load()
    {
        var models = Path.Combine(AppContext.BaseDirectory, "models", "v5");
        var engine = new RapidOcr();
        try
        {
            using var session = RapidOcr.GetDefaultSessionOptions();
            engine.InitModels(
                Path.Combine(models, "ch_PP-OCRv5_mobile_det.onnx"),
                Path.Combine(models, "ch_PP-LCNet_x0_25_textline_ori_cls_mobile.onnx"),
                Path.Combine(models, "latin_PP-OCRv5_rec_mobile_infer.onnx"),
                Path.Combine(models, "ppocrv5_latin_dict.txt"),
                session);
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    /// <summary>Decodes the photo and turns it upright by its EXIF orientation (phones store portrait photos rotated).</summary>
    private static SKBitmap? Decode(ReadOnlySpan<byte> image)
    {
        using var data = SKData.CreateCopy(image);
        using var codec = SKCodec.Create(data);
        if (codec is null)
        {
            return null;
        }

        var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null)
        {
            return null;
        }

        var upright = Upright(bitmap, codec.EncodedOrigin);
        if (!ReferenceEquals(upright, bitmap))
        {
            bitmap.Dispose();
        }

        return upright;
    }

    private static SKBitmap Upright(SKBitmap source, SKEncodedOrigin origin)
    {
        var degrees = origin switch
        {
            SKEncodedOrigin.BottomRight => 180,
            SKEncodedOrigin.RightTop => 90,
            SKEncodedOrigin.LeftBottom => 270,
            _ => 0,
        };
        if (degrees == 0)
        {
            return source;
        }

        var sideways = degrees != 180;
        var target = new SKBitmap(sideways ? source.Height : source.Width, sideways ? source.Width : source.Height);
        using var canvas = new SKCanvas(target);
        switch (degrees)
        {
            case 90:
                canvas.Translate(source.Height, 0);
                break;
            case 180:
                canvas.Translate(source.Width, source.Height);
                break;
            default:
                canvas.Translate(0, source.Width);
                break;
        }

        canvas.RotateDegrees(degrees);
        using var picture = SKImage.FromBitmap(source);
        canvas.DrawImage(picture, 0, 0, SKSamplingOptions.Default);
        return target;
    }

    private static double Height(SKPointI[]? box) => box is { Length: >= 4 } ? Math.Max(Distance(box[0], box[3]), Distance(box[1], box[2])) : 0;

    private static double Distance(SKPointI a, SKPointI b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
