using Alcifra.OfficePreview;
using Alcifra.PdfAnnotations;
using Alcifra.UnitTests.OfficePreview;
using Reader = UglyToad.PdfPig;

namespace Alcifra.UnitTests;

// ADR 1275: the quick-look page model drawn to PDF by the PdfAnnotations writer — the server preview on an
// installation without Gotenberg. Text stays a real searchable text layer; geometry, colour, highlight, underline,
// strike and pictures are drawn; a picture the writer cannot decode keeps its box.
public sealed class QuickLookPdfTests
{
    [Fact]
    public void Pages_text_geometry_and_the_embedded_faces_are_written_and_read_back()
    {
        var document = new QuickLookDocument(
        [
            new QuickLookPage(600, 800,
            [
                new QuickLookRectangle(10, 10, 100, 40, "#EEEEEE", "#333333", 1),
                new QuickLookLine(0, 60, 200, 60, "#000000", 1),
                new QuickLookTextLine(50, 100, 300, 18,
                [
                    new QuickLookRun("Heading", new QuickLookTextStyle(null, 14, Bold: true, Italic: true, Color: "#112233"), 0, 55),
                    new QuickLookRun(" ✓ done", new QuickLookTextStyle(null, 14, Underline: true, Strikethrough: true, Highlight: "#FFFF00"), 55, 50),
                ]),
                new QuickLookImage(100, 200, 80, 60, QuickLookFixtures.TinyPng, "image/png"),
                new QuickLookImage(200, 200, 40, 30, [1, 2, 3, 4], "image/png"),
            ]),
            new QuickLookPage(400, 300,
            [
                new QuickLookTextLine(10, 20, 150, 14,
                [
                    new QuickLookRun("Second page", new QuickLookTextStyle(null, 11), 0, 70),
                ]),
            ]),
        ], title: "Quick look PDF");

        var pdf = QuickLookPdf.Write(document);

        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
        using var read = Reader.PdfDocument.Open(pdf, new Reader.ParsingOptions());
        Assert.Equal(2, read.NumberOfPages);
        var first = read.GetPage(1);
        Assert.Equal(600, first.Width, 1);
        Assert.Equal(800, first.Height, 1);
        Assert.Contains("Heading", first.Text);
        Assert.Contains("✓", first.Text);
        Assert.Contains("done", first.Text);
        var second = read.GetPage(2);
        Assert.Equal(400, second.Width, 1);
        Assert.Equal(300, second.Height, 1);
        Assert.Contains("Second page", second.Text);
        Assert.Equal("Quick look PDF", read.Information.Title);
    }

    [Fact]
    public void A_document_with_no_pages_still_writes_one_blank_page()
    {
        var pdf = QuickLookPdf.Write(new QuickLookDocument([]));

        using var read = Reader.PdfDocument.Open(pdf, new Reader.ParsingOptions());
        Assert.Equal(1, read.NumberOfPages);
        Assert.Equal(595, read.GetPage(1).Width, 1);
        Assert.Equal(842, read.GetPage(1).Height, 1);
    }

    [Fact]
    public void A_quick_look_document_renders_end_to_end_from_ooxml()
    {
        var docx = QuickLookFixtures.Docx(
            "<p><pPr><pStyle val=\"Heading1\"/></pPr><r><t>QuickLook Server Heading</t></r></p>"
            + "<p><r><rPr><b/><sz val=\"28\"/></rPr><t>Bold server text</t></r></p>"
            + "<tbl><tblGrid><gridCol w=\"4000\"/></tblGrid>"
            + "<tr><tc><p><r><t>CellText</t></r></p></tc></tr></tbl>",
            stylesXml: "<styles><style styleId=\"Heading1\"><name val=\"heading 1\"/></style></styles>");
        var document = QuickLookEngine.Render(docx, "source.docx");
        Assert.NotNull(document);

        var pdf = QuickLookPdf.Write(document!);

        using var read = Reader.PdfDocument.Open(pdf, new Reader.ParsingOptions());
        Assert.Equal(1, read.NumberOfPages);
        Assert.Contains("QuickLook Server Heading", read.GetPage(1).Text);
        Assert.Contains("Bold server text", read.GetPage(1).Text);
        Assert.Contains("CellText", read.GetPage(1).Text);
    }
}
