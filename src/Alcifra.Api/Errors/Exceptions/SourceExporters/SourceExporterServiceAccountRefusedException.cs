using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>The service account named for an exporter is missing, inactive, or lacks the CanImport right.</summary>
public sealed class SourceExporterServiceAccountRefusedException : SourceExporterException
{
    private SourceExporterServiceAccountRefusedException(string message)
        : base("SOURCE_EXPORTER_SERVICE_ACCOUNT_REFUSED", StatusCodes.Status422UnprocessableEntity, message)
    {
    }

    public static SourceExporterServiceAccountRefusedException Missing(Guid id) =>
        new($"There is no service account with id {id} in this tenant.");

    public static SourceExporterServiceAccountRefusedException Inactive(string name) =>
        new($"The service account '{name}' is not active; a revoked service account cannot be a source exporter.");

    public static SourceExporterServiceAccountRefusedException CannotImport(string name) =>
        new($"The service account '{name}' lacks the CanImport right, which a source exporter needs.");
}
