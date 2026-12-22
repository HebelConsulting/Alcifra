using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>An exporter registration needs a name of at most 200 characters.</summary>
public sealed class SourceExporterNameInvalidException : SourceExporterException
{
    public SourceExporterNameInvalidException()
        : base("SOURCE_EXPORTER_NAME_INVALID", StatusCodes.Status422UnprocessableEntity,
            "A source exporter needs a name of at most 200 characters.")
    {
    }
}
