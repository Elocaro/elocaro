namespace Elocaro.Infrastructure.Receipts.Extraction;

public enum MeterPhotoProvider
{
    /// <summary>The vision model of the receipt provider (<c>ReceiptExtraction:Provider</c>), if there is one (default).</summary>
    Vision = 0,

    /// <summary>Text recognition by the <c>ocr</c> container (PP-OCR via ONNX, compose profile <c>ocr</c>); nothing leaves the server.</summary>
    LocalOcr = 1,
}

/// <summary>Configuration section <c>MeterPhotoReading</c>. Environment variable: <c>MeterPhotoReading__Provider</c>.</summary>
public sealed class MeterPhotoReadingOptions
{
    public const string Section = "MeterPhotoReading";

    /// <summary>"Vision" (default) or "LocalOcr"; empty means Vision.</summary>
    public string? Provider { get; set; }

    /// <summary>The <c>ocr</c> service for <see cref="MeterPhotoProvider.LocalOcr"/>.</summary>
    public OcrServiceOptions Ocr { get; set; } = new();

    /// <summary>The parsed <see cref="Provider"/>; unknown names fall back to <see cref="MeterPhotoProvider.Vision"/>.</summary>
    public MeterPhotoProvider ProviderKind =>
        Enum.TryParse<MeterPhotoProvider>(Provider?.Trim(), ignoreCase: true, out var kind) && Enum.IsDefined(kind) ? kind : MeterPhotoProvider.Vision;
}

public sealed class OcrServiceOptions
{
    /// <summary>Address of the <c>ocr</c> container on the internal network.</summary>
    public Uri BaseUrl { get; set; } = new("http://ocr:8080/");

    public int TimeoutSeconds { get; set; } = 60;
}
