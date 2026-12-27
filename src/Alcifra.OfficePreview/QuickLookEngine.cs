using System.IO.Compression;
using System.Xml;

namespace Alcifra.OfficePreview;

/// <summary>
/// The quick-look entry point (ADR 1269 §3): bytes + extension in, a format-neutral page model out, in memory, with
/// nothing touching disk. Returns null when the input is malformed, over a hard limit or an unsupported format —
/// the preview ladder then falls to its last state. Covers .xlsx/.ods/.csv, .docx/.odt, .pptx/.odp.
/// </summary>
public static class QuickLookEngine
{
    /// <summary>Whether the quick-look library renders this extension (the OOXML/ODF families and CSV).</summary>
    public static bool Supports(string? fileExtension)
    {
        var extension = NormalizeExtension(fileExtension);
        return extension is ".xlsx" or ".ods" or ".csv" or ".docx" or ".odt" or ".pptx" or ".odp";
    }

    public static QuickLookDocument? Render(byte[] bytes, string? fileNameOrExtension, ITextMeasurer? measurer = null, QuickLookOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        options ??= QuickLookOptions.Default;
        measurer ??= EstimatedTextMeasurer.Instance;
        if (bytes.Length > options.MaxInputBytes)
        {
            return null;
        }

        var extension = NormalizeExtension(fileNameOrExtension);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var document = extension switch
            {
                ".xlsx" => XlsxQuickLook.Parse(bytes, measurer, options),
                ".ods" => OdsQuickLook.Parse(bytes, measurer, options),
                ".csv" => CsvQuickLook.Parse(bytes, measurer, options),
                ".docx" => DocxQuickLook.Parse(bytes, measurer, options),
                ".odt" => OdtQuickLook.Parse(bytes, measurer, options),
                ".pptx" => PptxQuickLook.Parse(bytes, measurer, options),
                ".odp" => OdpQuickLook.Parse(bytes, measurer, options),
                _ => null,
            };
            cancellationToken.ThrowIfCancellationRequested();
            return document is { Pages.Count: > 0 } ? document : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Malformed or over a limit: no quick look. Common causes are an invalid zip, XML or limit breach —
            // caught here so a hostile document is a fallback, never an exception in a preview pane.
            return null;
        }
    }

    private static string NormalizeExtension(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var text = value.Trim().ToLowerInvariant();
        if (text.StartsWith('.'))
        {
            return text;
        }

        var dot = text.LastIndexOf('.');
        return dot >= 0 ? text[dot..] : $".{text}";
    }
}
