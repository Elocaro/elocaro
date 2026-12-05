namespace Elocaro.Application.Metering;

/// <summary>
/// Reads the reading from a photo of a meter with the provider that is configured for receipts (<c>ReceiptExtraction:Provider</c>). The result is
/// only a suggestion for the form; nothing is saved.
/// </summary>
public interface IMeterPhotoReading
{
    /// <summary>Whether photos can be read, and where they go; free of I/O.</summary>
    MeterPhotoReaderInfo Info { get; }

    Task<MeterPhotoResult> ReadAsync(Guid meterId, ReadOnlyMemory<byte> photo, CancellationToken cancellationToken = default);
}

/// <param name="Notice">Data protection notice for users (German).</param>
public sealed record MeterPhotoReaderInfo(bool Ready, bool SendsToThirdParty, string Notice);

/// <param name="Value">The reading on the photo; <c>null</c> if nothing could be read.</param>
/// <param name="Warnings">What to check before saving (German).</param>
/// <param name="Error">Why nothing could be read (German).</param>
public sealed record MeterPhotoResult(decimal? Value, IReadOnlyList<string> Warnings, string? Error)
{
    public static MeterPhotoResult Failed(string error) => new(null, [], error);
}
