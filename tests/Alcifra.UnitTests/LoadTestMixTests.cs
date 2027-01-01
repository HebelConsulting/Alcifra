using Alcifra.LoadTest;

namespace Alcifra.UnitTests;

// The client-kind mix of the load harness, including WebDAV as the fourth access method (ADR 1289).
public class LoadTestMixTests
{
    [Theory]
    [InlineData(40, 10, 10, 10, 10)]
    [InlineData(60, 15, 15, 15, 15)]
    [InlineData(80, 20, 20, 20, 20)]
    [InlineData(30, 8, 8, 7, 7)]
    [InlineData(10, 3, 3, 2, 2)]
    public void Default_splits_users_into_quarters_with_the_earliest_kinds_taking_the_remainder(
        int users, int browser, int desktop, int mobile, int webdav)
    {
        var mix = Mix.Default(users);

        Assert.Equal(["browser", "desktop", "mobile", "webdav"], Mix.Kinds);
        Assert.Equal(browser, mix["browser"]);
        Assert.Equal(desktop, mix["desktop"]);
        Assert.Equal(mobile, mix["mobile"]);
        Assert.Equal(webdav, mix["webdav"]);
        Assert.Equal(users, mix.Values.Sum());
    }

    [Fact]
    public void Parse_takes_four_counts()
    {
        var mix = Mix.Parse("10,10,10,10", 40);

        Assert.Equal(10, mix["webdav"]);
        Assert.Equal("10 browser / 10 desktop / 10 mobile / 10 webdav", Mix.Describe(mix));
    }

    [Fact]
    public void Parse_refuses_three_counts_now_that_webdav_is_a_kind()
    {
        var error = Assert.Throws<ArgumentException>(() => Mix.Parse("10,10,10", 30));

        Assert.Contains("four non-negative counts", error.Message);
    }

    [Fact]
    public void Parse_refuses_counts_that_do_not_add_up()
    {
        var error = Assert.Throws<ArgumentException>(() => Mix.Parse("10,10,10,11", 40));

        Assert.Contains("must agree", error.Message);
    }

    [Fact]
    public void WebDav_document_paths_are_escaped_and_live_in_each_accounts_own_folder()
    {
        Assert.Equal(
            "/webdav/Benchmark%20Repository/Load%20Test%20Uploads/Load%20Uploads%2003/dav-edit-03.txt",
            LoadFolder.WebDavDocumentPath("Benchmark Repository", 3));
        Assert.Equal(
            "/webdav/Benchmark%20Repository/Load%20Test%20Uploads/Load%20Uploads%2010",
            LoadFolder.WebDavFolderPath("Benchmark Repository", 10));
    }
}
