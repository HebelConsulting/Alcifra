using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>The requested certificate purpose is none of <c>reader</c> or <c>offlineSigning</c> (ADR 1230).</summary>
public sealed class CertificatePurposeUnknownException(string value)
    : CertificateException("CERTIFICATE_PURPOSE_UNKNOWN", StatusCodes.Status400BadRequest,
        $"The certificate purpose '{value}' is not known; it is reader or offlineSigning.")
{
}
