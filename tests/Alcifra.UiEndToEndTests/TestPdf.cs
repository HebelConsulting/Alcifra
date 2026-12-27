namespace Alcifra.UiEndToEndTests;

/// <summary>
/// A one-page PDF built in the test, for a document annotations apply to natively (ADR 1268): the annotation tools
/// are offered only where the overlay sits on the document's own pages — a PDF or image original, never a converted
/// preview.
/// </summary>
internal static class TestPdf
{
    public static byte[] OnePage()
    {
        using var document = new PdfSharp.Pdf.PdfDocument();
        document.AddPage();
        using var output = new MemoryStream();
        document.Save(output, false);
        return output.ToArray();
    }
}
