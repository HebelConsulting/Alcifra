using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Annotations;

/// <summary>
/// Annotations are offered only where they can be applied natively to the document (ADR 1268): a converted preview
/// — office and OpenDocument documents, mail, markdown, HTML, CSV, pretty-printed structured data — and plain text
/// have no pages of their own to anchor a mark. Mirrors the Annotations area's format refusal for the annotated-PDF
/// export (AnnotatedPdfUnsupportedException, also 415).
/// </summary>
public sealed class AnnotationsNotNativeException : AnnotationException
{
    public AnnotationsNotNativeException()
        : base("ANNOTATIONS_NOT_NATIVE", StatusCodes.Status415UnsupportedMediaType,
            "Annotations apply only to PDF and image originals, not to a converted preview.")
    {
    }
}
