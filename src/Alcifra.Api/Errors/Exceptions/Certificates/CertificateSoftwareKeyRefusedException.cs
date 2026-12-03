using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>
/// The enrolment declared a SOFTWARE key — one that is not held in hardware and can be exported from it — and the tenant
/// administrator has not allowed software keys (#385, core ADR 1128).
/// </summary>
public sealed class CertificateSoftwareKeyRefusedException : CertificateException
{
    public CertificateSoftwareKeyRefusedException()
        : base("CERTIFICATE_SOFTWARE_KEY_REFUSED", StatusCodes.Status403Forbidden,
            "This tenant accepts hardware-held reader keys only: this key is a software key, which can be exported from the device. "
            + "An administrator can allow software keys in the certificate policy, or enrol a hardware key (a phone's Secure Enclave "
            + "or StrongBox key, or a smart card).")
    {
    }
}
