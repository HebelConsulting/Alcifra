using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// ADR 1269 §1: the preview ladder shared by the desktop and the phone, so the two cannot drift — desktop order is
// installed office suite (never for sealed content) → server rendition → quick look; phone is server → quick look.
public sealed class OfficePreviewLadderTests
{
    [Theory]
    [InlineData(".docx")]
    [InlineData(".xlsx")]
    [InlineData(".pptx")]
    [InlineData(".odt")]
    [InlineData(".ods")]
    [InlineData(".odp")]
    [InlineData(".doc")]
    [InlineData(".xls")]
    [InlineData(".ppt")]
    [InlineData(".rtf")]
    [InlineData(".csv")]
    [InlineData(".DOCX")]
    public void Office_and_OpenDocument_formats_are_governed_by_the_ladder(string extension) =>
        Assert.True(OfficePreviewLadder.IsOffice(extension));

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".txt")]
    [InlineData(".md")]
    [InlineData(".html")]
    [InlineData(".eml")]
    [InlineData(".msg")]
    [InlineData(".json")]
    [InlineData(".xml")]
    [InlineData("")]
    [InlineData(null)]
    public void Original_and_other_converted_formats_are_not(string? extension) =>
        Assert.False(OfficePreviewLadder.IsOffice(extension));

    [Fact]
    public void Desktop_with_an_installed_suite_tries_it_first_then_the_server_then_quick_look()
    {
        Assert.Equal(
            [OfficePreviewSource.InstalledSuite, OfficePreviewSource.Server, OfficePreviewSource.QuickLook],
            OfficePreviewLadder.Order(desktop: true, installedSuiteFound: true));
    }

    [Fact]
    public void Desktop_without_an_installed_suite_and_the_phone_try_the_server_then_quick_look()
    {
        Assert.Equal(
            [OfficePreviewSource.Server, OfficePreviewSource.QuickLook],
            OfficePreviewLadder.Order(desktop: true, installedSuiteFound: false));
        Assert.Equal(
            [OfficePreviewSource.Server, OfficePreviewSource.QuickLook],
            OfficePreviewLadder.Order(desktop: false, installedSuiteFound: true));
    }

    [Fact]
    public void Sealed_content_never_goes_to_the_installed_suite()
    {
        Assert.False(OfficePreviewLadder.AllowsInstalledSuite(contentSealed: true));
        Assert.True(OfficePreviewLadder.AllowsInstalledSuite(contentSealed: false));
    }

    [Fact]
    public void Quick_look_covers_the_ooxml_and_odf_families_and_csv_but_not_legacy_or_rtf()
    {
        foreach (var extension in new[] { ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".csv" })
        {
            Assert.True(OfficePreviewLadder.QuickLookSupports(extension), extension);
        }

        foreach (var extension in new[] { ".doc", ".xls", ".ppt", ".rtf" })
        {
            Assert.False(OfficePreviewLadder.QuickLookSupports(extension), extension);
            Assert.True(OfficePreviewLadder.InstalledSuiteSupports(extension), extension);
        }
    }

    [Theory]
    [InlineData(OfficePreviewSource.Server, "server")]
    [InlineData(OfficePreviewSource.InstalledSuite, "installedSuite")]
    [InlineData(OfficePreviewSource.QuickLook, "quickLook")]
    public void Preview_sources_round_trip_on_the_wire(OfficePreviewSource source, string wire)
    {
        Assert.Equal(wire, OfficePreviewSources.ToWire(source));
        Assert.Equal(source, OfficePreviewSources.TryParse(wire));
        Assert.Equal(source, OfficePreviewSources.ParseOrServer(wire));
    }

    [Fact]
    public void An_absent_or_unknown_source_reads_as_the_server_sidecar()
    {
        Assert.Null(OfficePreviewSources.TryParse(null));
        Assert.Null(OfficePreviewSources.TryParse("something-else"));
        Assert.Equal(OfficePreviewSource.Server, OfficePreviewSources.ParseOrServer(null));
        Assert.Equal(OfficePreviewSource.Server, OfficePreviewSources.ParseOrServer("something-else"));
    }

    [Fact]
    public void A_server_answer_of_original_bytes_for_an_office_format_is_not_a_usable_rendition()
    {
        // previewConverted == false for an office extension means the server returned the original file (its
        // conversion failed or is unconfigured): never rasterised, the ladder continues.
        Assert.False(OfficePreviewLadder.IsUsableServerRendition(previewConverted: false, ".docx"));
        Assert.True(OfficePreviewLadder.IsUsableServerRendition(previewConverted: true, ".docx"));

        // For every other format the flag keeps its old meaning.
        Assert.True(OfficePreviewLadder.IsUsableServerRendition(previewConverted: false, ".pdf"));
        Assert.True(OfficePreviewLadder.IsUsableServerRendition(previewConverted: false, ".eml"));
    }
}
