using Elocaro.Application.Files;

namespace Elocaro.Web.Components.Controls;

/// <summary>A file chosen by the user; the stream is only opened when the page reads it.</summary>
public sealed record FileSelection(string Name, long Length, string ContentType, Func<Stream> Open)
{
    /// <summary>
    /// Wraps <paramref name="open"/> so that a file above <paramref name="maxBytes"/> is rejected with a <see cref="FileRejectedException"/>
    /// (which every page shows below the field) instead of the <see cref="IOException"/> of the browser file stream.
    /// </summary>
    public static Func<Stream> Limited(long length, long maxBytes, Func<Stream> open)
    {
        ArgumentNullException.ThrowIfNull(open);
        return () =>
        {
            if (length > maxBytes)
            {
                throw TooLarge(maxBytes);
            }

            try
            {
                return open();
            }
            catch (IOException ex)
            {
                throw TooLarge(maxBytes, ex);
            }
        };
    }

    private static FileRejectedException TooLarge(long maxBytes, Exception? inner = null)
    {
        var message = $"Die Datei ist zu groß (höchstens {Math.Max(1, maxBytes / 1024 / 1024)} MB).";
        return inner is null ? new FileRejectedException(message) : new FileRejectedException(message, inner);
    }
}
