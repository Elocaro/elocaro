using Elocaro.Application.Files;
using Elocaro.Web.Components.Controls;

namespace Elocaro.Web.Tests.Controls;

public class FileSelectionTests
{
    private const long Limit = 25 * 1024 * 1024;

    [Fact]
    public void A_file_above_the_limit_is_rejected_with_a_message_before_it_is_opened()
    {
        var opened = false;
        var open = FileSelection.Limited(Limit + 1, Limit, () =>
        {
            opened = true;
            return new MemoryStream();
        });

        var ex = Assert.Throws<FileRejectedException>(open);

        Assert.Equal("Die Datei ist zu groß (höchstens 25 MB).", ex.Message);
        Assert.False(opened);
    }

    [Fact]
    public void The_io_error_of_the_browser_stream_becomes_the_same_rejection()
    {
        var open = FileSelection.Limited(1, Limit, () => throw new IOException("Supplied file with size 30000000 bytes exceeds the maximum of 26214400 bytes."));

        var ex = Assert.Throws<FileRejectedException>(open);

        Assert.Equal("Die Datei ist zu groß (höchstens 25 MB).", ex.Message);
    }

    [Fact]
    public void A_file_within_the_limit_is_opened()
    {
        using var stream = FileSelection.Limited(10, Limit, () => new MemoryStream([1, 2, 3]))();

        Assert.Equal(3, stream.Length);
    }
}
