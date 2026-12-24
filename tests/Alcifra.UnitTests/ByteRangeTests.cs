using Alcifra.Api.Http;

namespace Alcifra.UnitTests;

// The one Range-header parser shared by WebDAV reads, the at-rest token door and the strict-tier envelope door.
public sealed class ByteRangeTests
{
    [Theory]
    [InlineData(null, 100, false, false, 0, 0)]
    [InlineData("", 100, false, false, 0, 0)]
    [InlineData("items=0-4", 100, false, false, 0, 0)]
    [InlineData("bytes=0-9", 100, true, true, 0, 9)]
    [InlineData("bytes=90-", 100, true, true, 90, 99)]
    [InlineData("bytes=-10", 100, true, true, 90, 99)]
    [InlineData("bytes=10-500", 100, true, true, 10, 99)]
    [InlineData("bytes=-500", 100, true, true, 0, 99)]
    [InlineData("bytes=0-1,5-6", 100, true, true, 0, 1)]
    [InlineData("bytes=100-", 100, true, false, 0, 0)]
    [InlineData("bytes=50-40", 100, true, false, 0, 0)]
    [InlineData("bytes=-0", 100, true, false, 0, 0)]
    [InlineData("bytes=abc", 100, true, false, 0, 0)]
    [InlineData("bytes=0-1", 0, true, false, 0, 0)]
    public void Parses_a_single_byte_range(string? header, long size, bool present, bool ok, long from, long to)
    {
        Assert.Equal((present, ok, from, to), ByteRange.Parse(header, size));
    }

    [Fact]
    public void Formats_both_content_range_headers()
    {
        Assert.Equal("bytes 0-9/100", ByteRange.ContentRange(0, 9, 100));
        Assert.Equal("bytes */100", ByteRange.Unsatisfiable(100));
    }
}
