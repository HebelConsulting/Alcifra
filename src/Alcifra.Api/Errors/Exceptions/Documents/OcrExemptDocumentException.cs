using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Documents;

/// <summary>An electronic invoice is never OCR-converted (ADR 1180): its PDF carries the XML data layer an OCR
/// successor version would rewrite, and it is already machine-readable.</summary>
public sealed class OcrExemptDocumentException : DocumentException
{
    public OcrExemptDocumentException()
        : base("OCR_EXEMPT_DOCUMENT", StatusCodes.Status409Conflict,
            "This document is an electronic invoice; it is processed from its structured data and is never OCR-converted.")
    {
    }
}
