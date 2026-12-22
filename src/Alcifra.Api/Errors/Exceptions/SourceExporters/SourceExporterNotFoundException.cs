using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>No source exporter of this tenant has this id.</summary>
public sealed class SourceExporterNotFoundException : SourceExporterException
{
    public SourceExporterNotFoundException(Guid id)
        : base("SOURCE_EXPORTER_NOT_FOUND", StatusCodes.Status404NotFound, $"There is no source exporter with id {id}.")
    {
    }
}
