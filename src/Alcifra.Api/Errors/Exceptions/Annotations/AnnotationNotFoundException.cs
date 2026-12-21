using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Annotations;

/// <summary>No annotation with this id exists on the named document version (ADR 1230 slice 3).</summary>
public sealed class AnnotationNotFoundException()
    : AnnotationException("ANNOTATION_NOT_FOUND", StatusCodes.Status404NotFound, "The annotation was not found.")
{
}
