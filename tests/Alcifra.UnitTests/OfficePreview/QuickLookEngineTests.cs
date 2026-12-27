using System.Globalization;
using System.Text;
using Alcifra.OfficePreview;

namespace Alcifra.UnitTests.OfficePreview;

// ADR 1269 §3: the shared quick-look library parses OOXML/ODF zip+XML and CSV, in memory, within the safety
// bounds, into the format-neutral page model both clients draw — and keeps the text so find works over it.
public sealed class QuickLookEngineTests
{
    private static string TextOf(QuickLookDocument document) =>
        string.Join("\n", document.Pages.SelectMany(p => p.Elements.OfType<QuickLookTextLine>())
            .Select(line => string.Concat(line.Runs.Select(r => r.Text))));

    private static IEnumerable<QuickLookRun> RunsOf(QuickLookDocument document) =>
        document.Pages.SelectMany(p => p.Elements.OfType<QuickLookTextLine>()).SelectMany(l => l.Runs);

    [Fact]
    public void Docx_reads_headings_runs_a_table_a_page_break_a_picture_and_the_header()
    {
        var bytes = QuickLookFixtures.Docx(
            "<p><pPr><pStyle val=\"Heading1\"/></pPr><r><t>Quarterly report</t></r></p>" +
            "<p><r><rPr><b/><sz val=\"24\"/><color val=\"FF0000\"/></rPr><t>Bold red 12pt</t></r><r><t> and plain</t></r></p>" +
            "<p><r><drawing><extent cx=\"1270000\" cy=\"635000\"/><blip embed=\"rId5\"/></drawing></r></p>" +
            "<tbl><tblGrid><gridCol w=\"4000\"/><gridCol w=\"4000\"/></tblGrid>" +
            "<tr><tc><p><r><t>A1</t></r></p></tc><tc><p><r><t>B1</t></r></p></tc></tr>" +
            "<tr><tc><p><r><t>A2</t></r></p></tc><tc><p><r><t>B2</t></r></p></tc></tr></tbl>" +
            "<p><r><br type=\"page\"/></r><r><t>Second page</t></r></p>",
            stylesXml: "<styles><style styleId=\"Heading1\"><name val=\"heading 1\"/></style></styles>",
            relsXml: "<Relationship Id=\"rId5\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/image1.png\"/>" +
                     "<Relationship Id=\"rId9\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/header\" Target=\"header1.xml\"/>",
            extra: [("word/media/image1.png", QuickLookFixtures.TinyPng), ("word/header1.xml", Encoding.UTF8.GetBytes("<hdr><p><r><t>Header text</t></r></p></hdr>"))]);

        var document = QuickLookEngine.Render(bytes, ".docx");

        Assert.NotNull(document);
        Assert.Equal(2, document!.Pages.Count);
        var text = TextOf(document);
        Assert.Contains("Quarterly report", text);
        Assert.Contains("Bold red 12pt and plain", text);
        Assert.Contains("A1", text);
        Assert.Contains("B2", text);
        Assert.Contains("Second page", text);
        Assert.Contains("Header text", text);

        var heading = RunsOf(document).Single(r => r.Text.Contains("Quarterly report"));
        Assert.True(heading.Style.Bold);
        Assert.Equal(18, heading.Style.FontSize);

        var boldRed = RunsOf(document).Single(r => r.Text.Contains("Bold red 12pt"));
        Assert.True(boldRed.Style.Bold);
        Assert.Equal(12, boldRed.Style.FontSize);
        Assert.Equal("#FF0000", boldRed.Style.Color);

        var image = document.Pages.SelectMany(p => p.Elements).OfType<QuickLookImage>().Single();
        Assert.Equal(100, image.Width, 3);
        Assert.Equal(50, image.Height, 3);
        Assert.Equal("image/png", image.ContentType);

        Assert.Contains(document.Pages.SelectMany(p => p.Elements).OfType<QuickLookRectangle>(), r => r.Stroke == "#808080");
    }

    [Fact]
    public void Xlsx_reads_cached_values_styles_dates_booleans_merges_and_column_widths()
    {
        var serial = 46037d;
        var expectedDate = new DateTime(1899, 12, 30).AddDays(serial).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var styles =
            "<styleSheet><fonts><font><sz val=\"12\"/><b/></font><font><sz val=\"10\"/></font></fonts>" +
            "<fills><fill/><fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFFF2CC\"/></patternFill></fill></fills>" +
            "<cellXfs><xf fontId=\"1\" fillId=\"0\" numFmtId=\"0\"/><xf fontId=\"0\" fillId=\"1\" numFmtId=\"0\"/><xf fontId=\"0\" fillId=\"0\" numFmtId=\"14\"/></cellXfs></styleSheet>";
        var bytes = QuickLookFixtures.Xlsx(
            "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\"><v>42</v></c><c r=\"C1\" s=\"1\" t=\"inlineStr\"><is><t>Styled</t></is></c></row>" +
            "<row r=\"2\"><c r=\"A2\" s=\"2\"><v>" + serial.ToString(CultureInfo.InvariantCulture) + "</v></c><c r=\"B2\" t=\"b\"><v>1</v></c><c r=\"C2\" t=\"s\"><v>1</v></c></row>" +
            "<row r=\"3\"><c r=\"A3\" t=\"s\"><v>2</v></c></row>",
            sharedStringsXml: "<sst><si><t>Hello</t></si><si><t>World</t></si><si><t>Merged</t></si></sst>",
            stylesXml: styles,
            colsXml: "<col min=\"1\" max=\"1\" width=\"20\" customWidth=\"1\"/>",
            mergesXml: "<mergeCell ref=\"A3:B3\"/>");

        var document = QuickLookEngine.Render(bytes, "report.xlsx");

        Assert.NotNull(document);
        var text = TextOf(document!);
        Assert.Contains("Hello", text);
        Assert.Contains("42", text);
        Assert.Contains("Styled", text);
        Assert.Contains("World", text);
        Assert.Contains("TRUE", text);
        Assert.Contains(expectedDate, text);
        Assert.Contains("Merged", text);

        var styled = RunsOf(document!).Single(r => r.Text.Contains("Styled"));
        Assert.True(styled.Style.Bold);
        Assert.Equal(12, styled.Style.FontSize);
        // A merged cell's covered neighbour is not drawn as a second "Merged": one text line carries it.
        Assert.Single(document!.Pages.SelectMany(p => p.Elements).OfType<QuickLookTextLine>(),
            l => l.Runs.Any(r => r.Text.Contains("Merged")));
        Assert.Contains(document!.Pages.SelectMany(p => p.Elements).OfType<QuickLookRectangle>(), r => r.Fill == "#FFF2CC");
    }

    [Fact]
    public void Pptx_reads_slide_size_shapes_title_and_body_text_and_run_formatting()
    {
        var presentation = "<presentation xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sldSz cx=\"9144000\" cy=\"5143500\"/><sldIdLst><sldId id=\"256\" r:id=\"rId2\"/></sldIdLst></presentation>";
        var slide =
            "<slide xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><cSld><spTree>" +
            "<sp><nvSpPr><nvPr><ph type=\"title\"/></nvPr></nvSpPr><spPr><xfrm><off x=\"457200\" y=\"274638\"/><ext cx=\"8229600\" cy=\"1143000\"/></xfrm><solidFill><srgbClr val=\"1F4E79\"/></solidFill></spPr>" +
            "<txBody><p><pPr algn=\"ctr\"/><r><rPr sz=\"3000\" b=\"1\"><solidFill><srgbClr val=\"FFFFFF\"/></solidFill></rPr><t>Slide title</t></r></p></txBody></sp>" +
            "<sp><nvSpPr><nvPr/></nvSpPr><spPr><xfrm><off x=\"457200\" y=\"1600200\"/><ext cx=\"8229600\" cy=\"3000000\"/></xfrm></spPr>" +
            "<txBody><p><r><rPr sz=\"1800\"/><t>First bullet</t></r><br/><r><t>Second line</t></r></p></txBody></sp>" +
            "</spTree></cSld></slide>";

        var document = QuickLookEngine.Render(QuickLookFixtures.Pptx(slide, presentation), ".pptx");

        Assert.NotNull(document);
        var page = Assert.Single(document!.Pages);
        Assert.Equal(720, page.Width, 1);
        Assert.Equal(405, page.Height, 1);
        var text = TextOf(document);
        Assert.Contains("Slide title", text);
        Assert.Contains("First bullet", text);
        Assert.Contains("Second line", text);

        var title = RunsOf(document).Single(r => r.Text.Contains("Slide title"));
        Assert.True(title.Style.Bold);
        Assert.Equal(30, title.Style.FontSize);
        Assert.Equal("#FFFFFF", title.Style.Color);
        Assert.Contains(page.Elements.OfType<QuickLookRectangle>(), r => r.Fill == "#1F4E79");
    }

    [Fact]
    public void Odt_reads_headings_paragraph_styles_spans_lists_tables_and_page_geometry()
    {
        var styles =
            "<document-styles><styles>" +
            "<page-layout-properties page-width=\"21cm\" page-height=\"29.7cm\" margin-left=\"2cm\" margin-right=\"2cm\" margin-top=\"2cm\" margin-bottom=\"2cm\"/>" +
            "<style name=\"Bold\" family=\"text\"><text-properties font-weight=\"bold\" font-size=\"14pt\" color=\"#0000FF\"/></style>" +
            "<style name=\"Center\" family=\"paragraph\"><paragraph-properties text-align=\"center\"/></style>" +
            "</styles></document-styles>";
        var body =
            "<h outline-level=\"1\">Heading one</h>" +
            "<p style-name=\"Center\"><span style-name=\"Bold\">Styled</span> plain <s c=\"2\"/>tail</p>" +
            "<list><list-item><p>First item</p></list-item><list-item><p>Second item</p></list-item></list>" +
            "<table><table-column number-columns-repeated=\"2\"/><table-row><table-cell><p>Cell 1</p></table-cell><table-cell><p>Cell 2</p></table-cell></table-row></table>";

        var document = QuickLookEngine.Render(QuickLookFixtures.Odt(body, styles), ".odt");

        Assert.NotNull(document);
        var page = Assert.Single(document!.Pages);
        Assert.Equal(595.28, page.Width, 1);
        Assert.Equal(841.89, page.Height, 1);
        var text = TextOf(document);
        Assert.Contains("Heading one", text);
        Assert.Contains("Styled plain", text);
        Assert.Contains("tail", text);
        Assert.Contains("• First item", text);
        Assert.Contains("• Second item", text);
        Assert.Contains("Cell 1", text);
        Assert.Contains("Cell 2", text);

        var bold = RunsOf(document).Single(r => r.Text.Contains("Styled"));
        Assert.True(bold.Style.Bold);
        Assert.Equal(14, bold.Style.FontSize);
        Assert.Equal("#0000FF", bold.Style.Color);
        var heading = RunsOf(document).Single(r => r.Text.Contains("Heading one"));
        Assert.True(heading.Style.Bold);
        Assert.Equal(18, heading.Style.FontSize);
    }

    [Fact]
    public void Ods_reads_float_percentage_date_string_and_column_width()
    {
        var table =
            "<table name=\"Sheet1\">" +
            "<table-column number-columns-repeated=\"2\" style-name=\"co1\"/>" +
            "<table-row><table-cell value-type=\"string\"><p>Alpha</p></table-cell><table-cell value-type=\"float\" value=\"12.5\"><p>12.5</p></table-cell></table-row>" +
            "<table-row><table-cell value-type=\"percentage\" value=\"0.25\"><p>25%</p></table-cell><table-cell value-type=\"date\" date-value=\"2026-02-03\"><p>2026-02-03</p></table-cell></table-row>" +
            "<table-row number-rows-repeated=\"1024\"><table-cell number-columns-repeated=\"1024\"/></table-row>" +
            "</table>";
        var contentStyles = "<style name=\"co1\" family=\"table-column\"><table-column-properties column-width=\"2.5cm\"/></style>";

        var document = QuickLookEngine.Render(QuickLookFixtures.Ods(table, contentStyles), ".ods");

        Assert.NotNull(document);
        var text = TextOf(document!);
        Assert.Contains("Alpha", text);
        Assert.Contains("12.5", text);
        Assert.Contains("25.00%", text);
        Assert.Contains("2026-02-03", text);
        // 2.5 cm ≈ 70.9 pt — the column is rendered noticeably wider than the 64 pt default.
        var header = document!.Pages[0].Elements.OfType<QuickLookRectangle>().Where(r => r.Fill == "#F2F2F2").ToList();
        Assert.Contains(header, r => r.Width is > 69 and < 73);
    }

    [Fact]
    public void Odp_reads_slide_size_text_boxes_spans_and_shapes()
    {
        var styles =
            "<document-styles><styles>" +
            "<page-layout-properties page-width=\"28cm\" page-height=\"15.75cm\"/>" +
            "<style name=\"gr1\" family=\"graphic\"><graphic-properties fill=\"solid\" fill-color=\"#00AA00\" stroke=\"solid\" stroke-width=\"0.05cm\" stroke-color=\"#000000\"/></style>" +
            "<style name=\"T1\" family=\"paragraph\"><paragraph-properties text-align=\"center\"/><text-properties font-size=\"24pt\"/></style>" +
            "<style name=\"B1\" family=\"text\"><text-properties font-weight=\"bold\"/></style>" +
            "</styles></document-styles>";
        var pages =
            "<page><frame x=\"1cm\" y=\"1cm\" width=\"20cm\" height=\"3cm\"><text-box><p style-name=\"T1\"><span style-name=\"B1\">Title</span> text</p></text-box></frame>" +
            "<rect x=\"1cm\" y=\"5cm\" width=\"5cm\" height=\"2cm\" style-name=\"gr1\"/></page>";

        var document = QuickLookEngine.Render(QuickLookFixtures.Odp(pages, styles), ".odp");

        Assert.NotNull(document);
        var page = Assert.Single(document!.Pages);
        Assert.Equal(793.7, page.Width, 1);
        Assert.Equal(446.5, page.Height, 1);
        Assert.Contains("Title text", TextOf(document));
        var title = RunsOf(document).Single(r => r.Text.Contains("Title"));
        Assert.True(title.Style.Bold);
        Assert.Equal(24, title.Style.FontSize);
        var shape = page.Elements.OfType<QuickLookRectangle>().Single(r => r.Fill == "#00AA00");
        Assert.Equal("#000000", shape.Stroke);
        Assert.Equal(1.42, shape.StrokeWidth, 1);
        // Centred in a 20 cm box: the line starts well past the box's left edge.
        var paragraph = page.Elements.OfType<QuickLookTextLine>().First();
        Assert.True(paragraph.X > 100, $"centred line started at {paragraph.X:0.#} pt");
    }

    [Fact]
    public void Csv_detects_the_delimiter_quotes_fields_and_styles_a_header_row()
    {
        var bytes = Encoding.UTF8.GetBytes("Name;Amount\r\n\"Widget, large\";12.50\r\nGadget;7\r\n");

        var document = QuickLookEngine.Render(bytes, ".csv");

        Assert.NotNull(document);
        Assert.Contains("Widget, large", TextOf(document!));
        Assert.Contains("Gadget", TextOf(document));
        Assert.Contains("12.50", TextOf(document));
        var header = RunsOf(document!).Single(r => r.Text.Contains("Name"));
        Assert.True(header.Style.Bold);
        Assert.Contains(document!.Pages[0].Elements.OfType<QuickLookRectangle>(), r => r.Fill == "#EEEEEE");
    }

    [Fact]
    public void Words_are_normalised_to_the_page_with_a_top_left_origin()
    {
        var document = QuickLookEngine.Render(QuickLookFixtures.Docx("<p><r><t>Invoice AG-2026</t></r></p>"), ".docx");

        Assert.NotNull(document);
        var words = document!.Words().Single();
        Assert.Contains(words, w => w.Text == "Invoice");
        Assert.Contains(words, w => w.Text == "AG-2026");
        Assert.All(words, w =>
        {
            Assert.InRange(w.X, 0, 1);
            Assert.InRange(w.Y, 0, 1);
            Assert.InRange(w.Width, 0, 1);
            Assert.InRange(w.Height, 0, 1);
        });
    }

    [Fact]
    public void Limits_malformed_input_dtds_zip_bombs_and_unsupported_formats_are_refused_or_truncated()
    {
        var docx = QuickLookFixtures.Docx("<p><r><t>One</t></r></p><p><r><br type=\"page\"/></r><r><t>Two</t></r></p>");
        var truncated = QuickLookEngine.Render(docx, ".docx", options: new QuickLookOptions { MaxPages = 1 });
        Assert.NotNull(truncated);
        Assert.True(truncated!.Truncated);
        Assert.Single(truncated.Pages);

        Assert.Null(QuickLookEngine.Render(docx, ".docx", options: new QuickLookOptions { MaxInputBytes = 8 }));
        Assert.Null(QuickLookEngine.Render(docx, ".pdf"));
        Assert.Null(QuickLookEngine.Render([1, 2, 3, 4], ".docx"));
        Assert.Null(QuickLookEngine.Render([], ".docx"));

        // A zip whose declared uncompressed size exceeds the cap is refused before reading.
        Assert.Null(QuickLookEngine.Render(QuickLookFixtures.Docx("<p><r><t>" + new string('a', 4000) + "</t></r></p>"), ".docx",
            options: new QuickLookOptions { MaxUncompressedBytes = 1000 }));

        // A DTD in a part is refused by the XML reader (no entity expansion, no external fetch).
        var dtd = QuickLookFixtures.Zip(("word/document.xml", "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><document><body><p><r><t>&xxe;</t></r></p></body></document>"));
        Assert.Null(QuickLookEngine.Render(dtd, ".docx"));

        // Over the image cap a picture keeps its box rather than its bytes.
        var withImage = QuickLookFixtures.Docx(
            "<p><r><drawing><extent cx=\"1270000\" cy=\"635000\"/><blip embed=\"rId5\"/></drawing></r></p>",
            relsXml: "<Relationship Id=\"rId5\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/image1.png\"/>",
            extra: [("word/media/image1.png", QuickLookFixtures.TinyPng)]);
        var noImages = QuickLookEngine.Render(withImage, ".docx", options: new QuickLookOptions { MaxImages = 0 });
        Assert.NotNull(noImages);
        Assert.Empty(noImages!.Pages.SelectMany(p => p.Elements).OfType<QuickLookImage>());
        Assert.Contains(noImages.Pages.SelectMany(p => p.Elements).OfType<QuickLookRectangle>(), r => r.Fill == "#F5F5F5");
    }
}
