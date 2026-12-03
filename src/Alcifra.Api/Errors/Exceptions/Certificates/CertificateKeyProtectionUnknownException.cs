using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Certificates;

/// <summary>An enrolment declared a key protection this installation does not know (#385, core ADR 1128).</summary>
public sealed class CertificateKeyProtectionUnknownException(string value)
    : CertificateException("CERTIFICATE_KEY_PROTECTION_UNKNOWN", StatusCodes.Status400BadRequest,
        $"'{value}' is not a key protection. Leave it out, or name hardware (the key is held in a security chip) "
        + "or software (the key can be exported from the device).")
{
}
