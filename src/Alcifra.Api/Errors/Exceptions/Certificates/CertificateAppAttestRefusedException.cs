using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>The App Attest proof an enrolment carried does not verify (#385, core ADR 1129).</summary>
public sealed class CertificateAppAttestRefusedException(string reason)
    : CertificateException("CERTIFICATE_APP_ATTEST_REFUSED", StatusCodes.Status400BadRequest,
        $"The App Attest proof does not verify: {reason}")
{
}
