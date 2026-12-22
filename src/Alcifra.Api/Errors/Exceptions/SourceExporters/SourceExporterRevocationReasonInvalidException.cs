using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>A revocation reason is optional but, when given, at most 500 characters.</summary>
public sealed class SourceExporterRevocationReasonInvalidException : SourceExporterException
{
    public SourceExporterRevocationReasonInvalidException()
        : base("SOURCE_EXPORTER_REVOCATION_REASON_INVALID", StatusCodes.Status422UnprocessableEntity,
            "A revocation reason is at most 500 characters.")
    {
    }
}
