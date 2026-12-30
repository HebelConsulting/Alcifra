using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The filter grammar's size values (#2706): a non-negative number with an optional B/KB/MB/GB unit, any case,
// decimals allowed, 1024-based — the convention the clients DISPLAY sizes with, so `versionFileSize > 1 MB` selects
// what the tree shows as "1 MB" and up. A bare number is a byte count.
public class DocumentSizeTests
{
    [Theory]
    [InlineData("0", 0L)]
    [InlineData("10", 10L)]
    [InlineData("10 B", 10L)]
    [InlineData("1 KB", 1024L)]
    [InlineData("900 kb", 921600L)]
    [InlineData("1.5 MB", 1572864L)]
    [InlineData("1MB", 1048576L)]
    [InlineData("2 GB", 2147483648L)]
    [InlineData("1.5 TB", 1649267441664L)]
    public void A_size_parses_to_its_byte_count(string text, long bytes)
    {
        Assert.True(DocumentSize.TryParse(text, out var parsed), $"'{text}' should parse");
        Assert.Equal(bytes, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("MB")]
    [InlineData("ten MB")]
    [InlineData("10 XB")]
    [InlineData("-5 KB")]
    [InlineData("1.2.3 MB")]
    [InlineData("9999999999999999999 GB")]
    public void A_non_size_is_refused(string text) => Assert.False(DocumentSize.TryParse(text, out _));
}
