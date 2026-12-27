using System.IO.Compression;
using System.Text;

namespace Alcifra.UnitTests.OfficePreview;

/// <summary>Minimal OOXML/ODF packages built in memory for the quick-look reader tests. The readers match local names,
/// so the fixtures carry no namespace declarations — content, relationships and styles are what matter.</summary>
internal static class QuickLookFixtures
{
    public static byte[] Zip(params (string Path, string Content)[] files) => ZipWithBytes(files.Select(f => (f.Path, Encoding.UTF8.GetBytes(f.Content))).ToArray());

    public static byte[] ZipWithBytes(params (string Path, byte[] Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(content);
            }
        }

        return buffer.ToArray();
    }

    // A 1×1 transparent PNG.
    public static byte[] TinyPng => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    public static byte[] Docx(string bodyXml, string? stylesXml = null, string? relsXml = null, string? numberingXml = null, params (string Path, byte[] Content)[] extra)
    {
        var files = new List<(string Path, byte[] Content)>
        {
            ("word/document.xml", Encoding.UTF8.GetBytes($"<document><body>{bodyXml}</body></document>")),
        };
        if (stylesXml is not null)
        {
            files.Add(("word/styles.xml", Encoding.UTF8.GetBytes(stylesXml)));
        }

        if (relsXml is not null)
        {
            files.Add(("word/_rels/document.xml.rels", Encoding.UTF8.GetBytes($"<Relationships>{relsXml}</Relationships>")));
        }

        if (numberingXml is not null)
        {
            files.Add(("word/numbering.xml", Encoding.UTF8.GetBytes(numberingXml)));
        }

        files.AddRange(extra);
        return ZipWithBytes(files.ToArray());
    }

    public static byte[] Xlsx(string sheetXml, string? sharedStringsXml = null, string? stylesXml = null, string? colsXml = null, string? mergesXml = null)
    {
        return ZipWithBytes(
            ("xl/workbook.xml", Encoding.UTF8.GetBytes("<workbook xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>")),
            ("xl/_rels/workbook.xml.rels", Encoding.UTF8.GetBytes("<Relationships><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>")),
            ("xl/worksheets/sheet1.xml", Encoding.UTF8.GetBytes($"<worksheet>{(colsXml is null ? "" : $"<cols>{colsXml}</cols>")}<sheetData>{sheetXml}</sheetData>{(mergesXml is null ? "" : $"<mergeCells>{mergesXml}</mergeCells>")}</worksheet>")),
            ("xl/sharedStrings.xml", Encoding.UTF8.GetBytes(sharedStringsXml ?? "<sst/>")),
            ("xl/styles.xml", Encoding.UTF8.GetBytes(stylesXml ?? "<styleSheet/>")));
    }

    public static byte[] Pptx(string slideXml, string presentationXml)
    {
        return ZipWithBytes(
            ("ppt/presentation.xml", Encoding.UTF8.GetBytes(presentationXml)),
            ("ppt/_rels/presentation.xml.rels", Encoding.UTF8.GetBytes("<Relationships><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slide1.xml\"/></Relationships>")),
            ("ppt/slides/slide1.xml", Encoding.UTF8.GetBytes(slideXml)),
            ("ppt/slides/_rels/slide1.xml.rels", Encoding.UTF8.GetBytes("<Relationships/>")));
    }

    public static byte[] Odt(string bodyXml, string? stylesXml = null)
    {
        return ZipWithBytes(
            ("content.xml", Encoding.UTF8.GetBytes($"<document-content><body><text>{bodyXml}</text></body></document-content>")),
            ("styles.xml", Encoding.UTF8.GetBytes(stylesXml ?? "<document-styles><styles/></document-styles>")));
    }

    public static byte[] Ods(string tableXml, string? contentStyles = null, string? stylesXml = null)
    {
        return ZipWithBytes(
            ("content.xml", Encoding.UTF8.GetBytes($"<document-content><automatic-styles>{contentStyles}</automatic-styles><body><spreadsheet>{tableXml}</spreadsheet></body></document-content>")),
            ("styles.xml", Encoding.UTF8.GetBytes(stylesXml ?? "<document-styles><styles/></document-styles>")));
    }

    public static byte[] Odp(string pagesXml, string? stylesXml = null)
    {
        return ZipWithBytes(
            ("content.xml", Encoding.UTF8.GetBytes($"<document-content><automatic-styles/><body><presentation>{pagesXml}</presentation></body></document-content>")),
            ("styles.xml", Encoding.UTF8.GetBytes(stylesXml ?? "<document-styles><styles><page-layout-properties page-width=\"28cm\" page-height=\"15.75cm\"/></styles></document-styles>")));
    }
}
