using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>The caller may not manage source exporters: it lacks the CanManageServiceAccounts right.</summary>
public sealed class SourceExporterAdministrationRefusedException : SourceExporterException
{
    public SourceExporterAdministrationRefusedException()
        : base("SOURCE_EXPORTER_ADMINISTRATION_REFUSED", StatusCodes.Status403Forbidden,
            "Managing source exporters requires the CanManageServiceAccounts right.")
    {
    }
}
