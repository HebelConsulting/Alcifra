using Alcifra.Application.Abstractions;
using Alcifra.OfficePreview;
using Alcifra.PdfAnnotations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Alcifra.Infrastructure.Storage;

// The office-to-PDF conversion the RenditionService asks for (ADR 1275): Gotenberg when it is configured, and
// otherwise the shared quick-look page model drawn to PDF with the existing PDFsharp writer (Alcifra.PdfAnnotations).
// A Gotenberg that is configured but fails still propagates its failure — the RenditionService does not cache an
// approximate preview over an outage, and the next request retries the canonical conversion.
public sealed class ConfiguredOfficeConverter : IOfficeConverter
{
    private readonly GotenbergOfficeConverter _gotenberg;
    private readonly IOptions<GotenbergOptions> _options;
    private readonly ILogger<ConfiguredOfficeConverter> _logger;

    public ConfiguredOfficeConverter(
        GotenbergOfficeConverter gotenberg,
        IOptions<GotenbergOptions> options,
        ILogger<ConfiguredOfficeConverter> logger)
    {
        _gotenberg = gotenberg;
        _options = options;
        _logger = logger;
    }

    public Task<byte[]> ConvertToPdfAsync(byte[] source, string fileName, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(_options.Value.Url))
        {
            return _gotenberg.ConvertToPdfAsync(source, fileName, cancellationToken);
        }

        // Gotenberg-less installation: the OOXML/ODF/CSV families quick look covers get an approximate server PDF;
        // the legacy binary formats and RTF stay without a preview, exactly as before.
        var extension = Path.GetExtension(fileName);
        if (!QuickLookEngine.Supports(extension))
        {
            throw new InvalidOperationException($"Gotenberg is not configured and quick look cannot render '{fileName}'.");
        }

        var document = QuickLookEngine.Render(source, extension, EstimatedTextMeasurer.Instance, cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException($"Gotenberg is not configured and quick look could not render '{fileName}'.");
        _logger.LogDebug("Gotenberg is not configured; rendering the preview of {FileName} with quick look.", fileName);
        return Task.FromResult(QuickLookPdf.Write(document));
    }
}
