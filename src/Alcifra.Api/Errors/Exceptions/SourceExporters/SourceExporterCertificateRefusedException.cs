using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.SourceExporters;

/// <summary>The certificate fails the source-exporter policy (a private key, CA, envelope usage, weak or unreadable key, expired).</summary>
public sealed class SourceExporterCertificateRefusedException : SourceExporterException
{
    public SourceExporterCertificateRefusedException(string reason)
        : base("SOURCE_EXPORTER_CERTIFICATE_REFUSED", StatusCodes.Status422UnprocessableEntity, reason)
    {
    }
}
