using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.References;

/// <summary>No reference with this id sits in the named folder (ADR 1230 slice 3).</summary>
public sealed class ReferenceNotFoundException()
    : ReferenceException("REFERENCE_NOT_FOUND", StatusCodes.Status404NotFound, "The reference was not found.")
{
}
