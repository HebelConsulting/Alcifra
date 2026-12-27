using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// ADR 1268: annotations are offered only where they can be applied natively to the document — PDF originals and
// raster image originals. One shared predicate answers for the server, the offline responder and the offline edit
// session, so a converted preview is refused in the same places and offered in the same places.
public sealed class NativeAnnotationsTests
{
    [Theory]
    [InlineData(".pdf")]
    [InlineData(".PDF")]
    [InlineData(".png")]
    [InlineData(".jpg")]
    [InlineData(".jpeg")]
    [InlineData(".gif")]
    [InlineData(".bmp")]
    [InlineData(".tif")]
    [InlineData(".tiff")]
    [InlineData(".webp")]
    [InlineData("pdf")] // tolerant of an extension written without its dot
    public void Pdf_and_image_originals_are_natively_annotatable(string extension) =>
        Assert.True(NativeAnnotations.AppliesToExtension(extension));

    [Theory]
    [InlineData(".docx")]
    [InlineData(".xlsx")]
    [InlineData(".pptx")]
    [InlineData(".odt")]
    [InlineData(".ods")]
    [InlineData(".odp")]
    [InlineData(".csv")]
    [InlineData(".eml")]
    [InlineData(".msg")]
    [InlineData(".md")]
    [InlineData(".html")]
    [InlineData(".json")]
    [InlineData(".xml")]
    [InlineData(".txt")]
    [InlineData("")]
    [InlineData(null)]
    public void Converted_and_text_previews_are_not(string? extension) =>
        Assert.False(NativeAnnotations.AppliesToExtension(extension));

    [Fact]
    public void Object_keys_are_judged_by_their_own_extension()
    {
        Assert.True(NativeAnnotations.AppliesToObjectKey("tenants/t/2026/guid/content.pdf"));
        Assert.True(NativeAnnotations.AppliesToObjectKey("tenants/t/2026/guid/content.PNG"));
        Assert.False(NativeAnnotations.AppliesToObjectKey("tenants/t/2026/guid/content.docx"));
        Assert.False(NativeAnnotations.AppliesToObjectKey("tenants/t/2026/guid/content"));
        Assert.False(NativeAnnotations.AppliesToObjectKey(null));
    }
}
