namespace Alcifra.Domain.Masks;

public static partial class WellKnownMaskIds
{
    /// <summary>
    /// The well-known masks whose documents are NEVER OCR-converted (owner decision 2026-12-15, ADR 1180): an
    /// electronic invoice's PDF carries its XML data layer (ZUGFeRD/Factur-X) as an embedded attachment, which an
    /// OCR successor version would rewrite; the invoice is already machine-readable. Applied on every OCR path:
    /// the make-searchable rel and the OCR-language write are withheld, automatic OCR is not enqueued, and the
    /// worker, backfill and importer skip the document.
    /// </summary>
    public static readonly IReadOnlySet<Guid> OcrExemptMasks = new HashSet<Guid> { EInvoice };
}
