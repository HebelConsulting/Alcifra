using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>The source system is not a lower-case token (letters, digits and hyphens) of at most 100 characters.</summary>
public sealed class SourceExporterSourceSystemInvalidException : SourceExporterException
{
    public SourceExporterSourceSystemInvalidException(string value)
        : base("SOURCE_EXPORTER_SOURCE_SYSTEM_INVALID", StatusCodes.Status422UnprocessableEntity,
            $"'{value}' is not a valid source system: use lower-case letters, digits and hyphens, at most 100 characters (for example 'archive' or 'documents').")
    {
    }
}
