using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>The source exporter was already revoked; a revocation is one-way.</summary>
public sealed class SourceExporterAlreadyRevokedException : SourceExporterException
{
    public SourceExporterAlreadyRevokedException(string name)
        : base("SOURCE_EXPORTER_ALREADY_REVOKED", StatusCodes.Status409Conflict,
            $"The source exporter '{name}' is already revoked.")
    {
    }
}
