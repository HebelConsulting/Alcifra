using Alcifra.Presentation;

namespace Alcifra.UnitTests;

/// <summary>The shared file-size ladder shown in the details pane and IMAP detail rows.</summary>
public sealed class HumanFileSizeTests
{
    [Theory]
    [InlineData(0L, "0 Bytes")]
    [InlineData(1L, "1 Byte")]
    [InlineData(1023L, "1023 Bytes")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(1024L * 1024, "1 MB")]
    [InlineData(1024L * 1024 * 1024, "1 GB")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1 TB")]
    [InlineData(1649267441664L, "1.5 TB")]
    public void A_size_uses_the_bytes_to_terabytes_ladder(long bytes, string expected) =>
        Assert.Equal(expected, HumanFileSize.Format(bytes));

    [Fact]
    public void An_unknown_size_renders_empty() =>
        Assert.Equal(string.Empty, HumanFileSize.Format((long?)null));
}
